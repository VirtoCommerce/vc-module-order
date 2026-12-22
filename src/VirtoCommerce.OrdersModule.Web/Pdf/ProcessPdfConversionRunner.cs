using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>
/// Runs the VirtoCommerce.OrdersModule.PdfWorker executable in its own process per conversion, so a
/// wkhtmltopdf call that never returns can be killed on timeout instead of blocking the shared, not
/// thread-safe <c>DinkToPdf.SynchronizedConverter</c> for every other conversion.
/// </summary>
public sealed class ProcessPdfConversionRunner : IPdfConversionRunner
{
    private readonly string _workerDllPath;
    private readonly SemaphoreSlim _concurrencyLimiter;
    private readonly ILogger _logger;

    public ProcessPdfConversionRunner(string workerDllPath = null, int maxConcurrentConversions = 4, ILogger<ProcessPdfConversionRunner> logger = null)
    {
        _workerDllPath = workerDllPath ?? Path.Combine(AppContext.BaseDirectory, "PdfWorker", "VirtoCommerce.OrdersModule.PdfWorker.dll");
        _concurrencyLimiter = new SemaphoreSlim(maxConcurrentConversions, maxConcurrentConversions);
        _logger = logger ?? NullLogger<ProcessPdfConversionRunner>.Instance;
    }

    public async Task<byte[]> ConvertAsync(string htmlContent, PdfConversionSettings settings, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        await _concurrencyLimiter.WaitAsync(cancellationToken);
        try
        {
            return await ConvertCoreAsync(htmlContent, settings, timeout, cancellationToken);
        }
        finally
        {
            _concurrencyLimiter.Release();
        }
    }

    private async Task<byte[]> ConvertCoreAsync(string htmlContent, PdfConversionSettings settings, TimeSpan timeout, CancellationToken cancellationToken)
    {
        // Besides the one Module.PostInitialize runs at startup: a leftover from a crash is still too "fresh"
        // to remove at the very next restart (it may still be legitimately in flight), and a platform can stay
        // up for a long time between restarts. Running this same age-gated cleanup here too means a leftover
        // that has since aged past the threshold gets caught on the next conversion request, not only whenever
        // the platform next happens to restart.
        CleanUpStaleScopedTempDirectories(_logger);

        var workDir = Directory.CreateTempSubdirectory(ScopedTempDirectoryPrefix);

        try
        {
            var htmlFilePath = Path.Combine(workDir.FullName, "input.html");
            var outputFilePath = Path.Combine(workDir.FullName, "output.pdf");
            var requestFilePath = Path.Combine(workDir.FullName, "request.json");

            await File.WriteAllTextAsync(htmlFilePath, htmlContent, cancellationToken);

            var request = new PdfConversionRequest
            {
                HtmlFilePath = htmlFilePath,
                OutputFilePath = outputFilePath,
                Settings = settings,
            };
            await File.WriteAllTextAsync(requestFilePath, JsonSerializer.Serialize(request), cancellationToken);

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ResolveDotNetExecutable(),
                    ArgumentList = { _workerDllPath, requestFilePath },
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };

            // wkhtmltopdf creates its own internal temp files (e.g. "wktemp-*") under the process's temp
            // directory while converting. If the process is killed on timeout, those are never cleaned up by
            // wkhtmltopdf itself and would otherwise leak a full copy of the invoice's HTML into the shared
            // system temp folder indefinitely. Redirecting TMP/TEMP/TMPDIR to this request's own scoped workDir
            // means they're deleted along with it in the `finally` below, killed process or not.
            process.StartInfo.Environment["TMP"] = workDir.FullName;
            process.StartInfo.Environment["TEMP"] = workDir.FullName;
            process.StartInfo.Environment["TMPDIR"] = workDir.FullName;

            process.Start();
            var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

            try
            {
                if (!await WaitForExitOrKillAsync(process, timeout, _logger, cancellationToken))
                {
                    // Bounded the same as the kill attempt itself just made inside WaitForExitOrKillAsync: if
                    // that didn't manage to confirm the process actually exited, its stderr pipe may never
                    // close either, and this would otherwise wait for it forever - hanging the request (and
                    // holding its concurrency slot) instead of surfacing the timeout below.
                    await ObserveAsync(stderrTask.WaitAsync(KillWaitTimeout, CancellationToken.None));
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TimeoutException($"PDF generation did not complete within {timeout}.");
                }

                var stderr = await stderrTask;
                if (process.ExitCode != 0)
                {
                    // The worker's stderr can carry a full .NET stack trace (internal paths, type names) - log it
                    // server-side instead of putting it in the exception message, which the platform's generic
                    // exception handling can return to the API client as-is outside Development.
                    _logger.LogError("PDF generation failed (exit code {ExitCode}): {Stderr}", process.ExitCode, stderr);
                    throw new InvalidOperationException("PDF generation failed. See server logs for details.");
                }

                return await File.ReadAllBytesAsync(outputFilePath, cancellationToken);
            }
            catch
            {
                // WaitForExitOrKillAsync already kills the process on an ordinary timeout/cancellation, but any
                // other failure past this point (e.g. a misconfigured ConversionTimeout large enough to overflow
                // CancellationTokenSource's own ~49.7-day ceiling) would otherwise leave an already-started
                // worker process running unsupervised, with nothing left to ever stop it.
                await TryKillAsync(process, _logger);
                throw;
            }
        }
        finally
        {
            TryDeleteDirectory(workDir.FullName, _logger);
        }
    }

    /// <summary>
    /// Waits for <paramref name="process"/> to exit, killing its whole tree and returning
    /// <see langword="false"/> if it is still running after <paramref name="timeout"/> or
    /// <paramref name="cancellationToken"/> is cancelled first. Internal so the one real (non-mocked) test can
    /// exercise it directly against a hung process.
    /// </summary>
    internal static async Task<bool> WaitForExitOrKillAsync(Process process, TimeSpan timeout, ILogger logger = null, CancellationToken cancellationToken = default)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(timeoutCts.Token, cancellationToken);

        try
        {
            await process.WaitForExitAsync(linkedCts.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            await TryKillAsync(process, logger);
            return false;
        }
    }

    internal static string ResolveDotNetExecutable()
    {
        var currentProcessPath = Environment.ProcessPath;
        var currentProcessName = string.IsNullOrEmpty(currentProcessPath) ? null : Path.GetFileNameWithoutExtension(currentProcessPath);

        if (string.Equals(currentProcessName, "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return currentProcessPath;
        }

        // Under IIS in-process hosting (or any other host that isn't itself dotnet.exe), the host process has
        // no dotnet executable of its own, and PATH may not have one either - derive it from the shared
        // runtime's own install layout instead of depending on PATH.
        return TryResolveDotNetExecutableFromRuntimeDirectory() ?? "dotnet";
    }

    // ".../shared/Microsoft.NETCore.App/<version>" -> "<install>/dotnet[.exe]" - split out so a test can verify
    // the derivation itself without depending on (or mutating) the current process's own identity or PATH.
    internal static string TryResolveDotNetExecutableFromRuntimeDirectory()
    {
        var runtimeDirectory = RuntimeEnvironment.GetRuntimeDirectory();
        var installRoot = Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", ".."));
        var dotnetExecutableName = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        var candidatePath = Path.Combine(installRoot, dotnetExecutableName);

        return File.Exists(candidatePath) ? candidatePath : null;
    }

    private static async Task ObserveAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception)
        {
            // Only prevents an unobserved task exception; the caller is already failing for a better reason.
        }
    }

    // Bounds how long this waits for the OS to actually finish tearing the process down after Kill() returns -
    // Kill() only requests termination and returns immediately, it does not wait for it. Generous since this
    // only runs on an already-exceptional path (timeout, cancellation, or another failure).
    private static readonly TimeSpan KillWaitTimeout = TimeSpan.FromSeconds(10);

    private static async Task TryKillAsync(Process process, ILogger logger)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);

                // Awaited so ConvertCoreAsync's own `finally` (which deletes this process's scoped work
                // directory right after) doesn't race a process that is still tearing down and can still hold
                // an open handle there - its TMP/TEMP/TMPDIR point into that same directory.
                using var waitCts = new CancellationTokenSource(KillWaitTimeout);
                await process.WaitForExitAsync(waitCts.Token);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or OperationCanceledException)
        {
            // InvalidOperationException: already exited between the check and the call - nothing to log, this
            // one is the expected case. The rest are real problems worth knowing about: Win32Exception /
            // AggregateException means the OS refused or could not complete the kill (e.g. insufficient
            // privileges); OperationCanceledException means KillWaitTimeout elapsed before the OS finished
            // tearing it down (or confirmed it never would) - either way, the process may still be running.
            if (ex is not InvalidOperationException)
            {
                (logger ?? NullLogger.Instance).LogWarning(ex,
                    "Could not confirm invoice PDF worker process {ProcessId} was killed within {Timeout}; it may still be running.",
                    TryGetProcessId(process), KillWaitTimeout);
            }
        }
    }

    // Process.Id throws InvalidOperationException once the process has exited - which is exactly the state
    // TryKillAsync may be logging about, so the log message itself must tolerate it instead of masking the
    // real warning with a second exception.
    private static int? TryGetProcessId(Process process)
    {
        try
        {
            return process.Id;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void TryDeleteDirectory(string path, ILogger logger)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup; a lingering temp dir is not worth failing the request over, but silently
            // leaving the invoice's HTML (and, until killed, the worker's own TMP/TEMP/TMPDIR contents) behind
            // indefinitely is worth knowing about - CleanUpStaleScopedTempDirectories removes it eventually, but
            // only once it crosses the staleness threshold.
            logger.LogWarning(ex, "Failed to remove invoice PDF work directory {Directory} after conversion.", path);
        }
    }

    internal const string ScopedTempDirectoryPrefix = "vc-invoice-pdf-";

    // Module's own HtmlToPdfOptions validation caps ConversionTimeout at 24 hours, so no legitimately-still-
    // running conversion - on this process or another instance/process sharing the same temp folder - can be
    // older than that worst case plus a safety margin. Each conversion also keeps touching its own directory
    // for as long as it is genuinely active (its worker's TMP/TEMP/TMPDIR point at it, so wkhtmltopdf's own
    // temp files land there throughout the conversion), so only a directory whose last write is this old can
    // safely be assumed abandoned.
    private static readonly TimeSpan StaleScopedTempDirectoryAge = TimeSpan.FromHours(25);

    // This now runs before every conversion, not just once at startup - a directory this can never remove (e.g.
    // owned by a different OS user) would otherwise log the same warning on every single invoice indefinitely.
    // Logging it once per path is enough to surface the problem without spamming the log.
    private static readonly ConcurrentDictionary<string, byte> AlreadyWarnedAboutPaths = new();

    /// <summary>
    /// Removes every <see cref="ScopedTempDirectoryPrefix"/> directory under <paramref name="tempRoot"/> (the
    /// real system temp folder by default) that is older than <paramref name="staleAfter"/> - called both from
    /// <c>Module.PostInitialize</c> at startup and from <see cref="ConvertCoreAsync"/> before each conversion,
    /// so a leftover from a crash is caught promptly however the platform happens to come back up. Internal and
    /// parameterized so a test can exercise it against an isolated directory with a short threshold instead of
    /// the real system temp folder and a real multi-hour wait.
    /// </summary>
    internal static void CleanUpStaleScopedTempDirectories(ILogger logger, string tempRoot = null, TimeSpan? staleAfter = null)
    {
        var root = tempRoot ?? Path.GetTempPath();
        var threshold = staleAfter ?? StaleScopedTempDirectoryAge;

        string[] candidateDirectories;
        try
        {
            candidateDirectories = Directory.GetDirectories(root, $"{ScopedTempDirectoryPrefix}*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (AlreadyWarnedAboutPaths.TryAdd(root, 0))
            {
                logger.LogWarning(ex, "Failed to enumerate stale invoice PDF work directories under {TempPath}.", root);
            }
            return;
        }

        foreach (var directory in candidateDirectories)
        {
            try
            {
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(directory) < threshold)
                {
                    continue;
                }

                Directory.Delete(directory, recursive: true);
            }
            catch (DirectoryNotFoundException)
            {
                // A concurrent conversion removed its own directory after it was listed above. Not stale, just
                // gone: GetLastWriteTimeUtc reports a missing path as 1601, which looks older than any threshold.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (AlreadyWarnedAboutPaths.TryAdd(directory, 0))
                {
                    logger.LogWarning(ex, "Failed to remove stale invoice PDF work directory {Directory}.", directory);
                }
            }
        }
    }
}
