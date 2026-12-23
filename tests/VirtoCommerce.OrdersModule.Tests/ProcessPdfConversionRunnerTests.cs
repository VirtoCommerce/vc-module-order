extern alias PdfWorkerAssembly;

using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using PdfWorkerProgram = PdfWorkerAssembly::VirtoCommerce.OrdersModule.PdfWorker.Program;

namespace VirtoCommerce.OrdersModule.Tests;

[Collection("InvoicePdfPipeline")]
public class ProcessPdfConversionRunnerTests
{
    private static readonly string HangingProcessDllPath = Path.Combine(AppContext.BaseDirectory, "HangingTestProcess", "HangingTestProcess.dll");
    private static readonly string PdfWorkerDllPath = Path.Combine(AppContext.BaseDirectory, "PdfWorker", "VirtoCommerce.OrdersModule.PdfWorker.dll");

    [Fact]
    public async Task WaitForExitOrKillAsync_WhenProcessNeverReturns_KillsAndReportsTimeout()
    {
        // Arrange
        using var process = StartHangingProcess();

        // Act
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromMilliseconds(200), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        completedInTime.Should().BeFalse("the process never exits on its own - it must be reported as timed out, not succeeded");
        await WaitForProcessToExitAsync(process, TimeSpan.FromSeconds(10));
        process.HasExited.Should().BeTrue(
            "a conversion that never returns must actually be killed, not merely abandoned - an abandoned process would keep consuming resources forever");
    }

    [Fact]
    public async Task WaitForExitOrKillAsync_WhenProcessExitsInTime_ReturnsTrueWithoutKilling()
    {
        // Arrange: "dotnet --version" exits almost immediately on its own.
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { "--version" },
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.Start();

        // Act
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromSeconds(30), cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        completedInTime.Should().BeTrue();
        process.HasExited.Should().BeTrue();
    }

    [Fact]
    public async Task ConvertAsync_WhenOneConversionHangsOnNetworkResource_DoesNotBlockConcurrentConversion()
    {
        // Arrange
        await using var deadServer = DeadHttpServer.Start();
        var runner = new ProcessPdfConversionRunner();
        var hangingHtml = $"<html><body><img src=\"http://127.0.0.1:{deadServer.Port}/\"></body></html>";
        const string fastHtml = "<html><body>fast</body></html>";
        // Proxy is required (the worker now refuses to render without one). Pointing it at the dead server too
        // keeps the hang: it accepts the connection and never responds, same as a direct request would.
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = $"127.0.0.1:{deadServer.Port}" };

        // Act
        var hangingConversion = runner.ConvertAsync(hangingHtml, settings, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var stopwatch = Stopwatch.StartNew();
        var fastConversion = await runner.ConvertAsync(fastHtml, settings, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        stopwatch.Stop();

        // Assert
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
            "a conversion stuck on a dead external resource must not hold up an unrelated, fast conversion - " +
            "if it did, the fast conversion could only finish after the hanging one's own 10s timeout");
        fastConversion.Should().NotBeEmpty();
        var hangingAct = () => hangingConversion;
        await hangingAct.Should().ThrowAsync<TimeoutException>(
            "the hanging conversion must still fail on its own timeout, even though it no longer blocks anyone else");
    }

    [Fact]
    public async Task ConvertAsync_WhenConcurrencyLimitIsReached_QueuedCallBlocksUntilCancelledWithoutStartingItsOwnProcess()
    {
        // Arrange
        await using var deadServer = DeadHttpServer.Start();
        var runner = new ProcessPdfConversionRunner(maxConcurrentConversions: 1);
        var hangingHtml = $"<html><body><img src=\"http://127.0.0.1:{deadServer.Port}/\"></body></html>";
        // Proxy is required (the worker now refuses to render without one). Pointing it at the dead server too
        // keeps the hang: it accepts the connection and never responds, same as a direct request would.
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = $"127.0.0.1:{deadServer.Port}" };
        var firstConversion = runner.ConvertAsync(hangingHtml, settings, TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await WaitUntilAsync(
            () => CountScopedTempDirectories() > 0,
            TimeSpan.FromSeconds(5),
            TestContext.Current.CancellationToken);
        var tempDirCountWithFirstInFlight = CountScopedTempDirectories();

        // Act: queue a second call behind the only slot using a *live* token, not a pre-cancelled one - an
        // already-cancelled token throws at the very top of SemaphoreSlim.WaitAsync regardless of whether the
        // semaphore has any free capacity at all, so it would pass even with no concurrency limit in effect.
        // A live token forces the call to actually sit on the semaphore wait.
        using var queuedCts = new CancellationTokenSource();
        var queuedConversion = runner.ConvertAsync("<html><body>fast</body></html>", settings, TimeSpan.FromSeconds(30), queuedCts.Token);

        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        CountScopedTempDirectories().Should().Be(tempDirCountWithFirstInFlight,
            "with MaxConcurrentConversions=1 and the only slot held by the hanging conversion, the queued call " +
            "must still be waiting on the semaphore - it must never even reach the point of creating its own " +
            "scoped work directory, let alone start its own worker process");

        // Assert
        queuedCts.Cancel();
        var queuedAct = () => queuedConversion;
        await queuedAct.Should().ThrowAsync<OperationCanceledException>(
            "a call genuinely queued behind MaxConcurrentConversions=1 must respect its own cancellation instead " +
            "of waiting for the slot the hanging conversion is still holding");
        CountScopedTempDirectories().Should().Be(tempDirCountWithFirstInFlight,
            "cancelling a call that was genuinely blocked on the semaphore wait must never have let it create " +
            "its own work directory - or, therefore, start its own worker process - at any point");
        var firstAct = () => firstConversion;
        await firstAct.Should().ThrowAsync<TimeoutException>(
            "the first conversion must still run to its own timeout, unaffected by the queued call's cancellation");
    }

    [Fact]
    public async Task ConvertAsync_WhenRequestingExternalResource_SendsAnExplicitUserAgent()
    {
        // Arrange: the server doubles as the renderer's HTTP proxy, so it receives the resource request as sent.
        await using var server = RecordingHttpServer.Start();
        var runner = new ProcessPdfConversionRunner();
        const string html = "<html><body><img src=\"http://image.invalid/logo.png\"></body></html>";
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = $"127.0.0.1:{server.Port}" };

        // Act
        await runner.ConvertAsync(html, settings, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        // Assert
        server.LastRequest.Should().Contain("http://image.invalid/logo.png");
        server.LastRequest.Should().Contain("\r\nUser-Agent: Mozilla/5.0 (compatible; VirtoCommerce-InvoicePdf)\r\n",
            "wkhtmltopdf's own default carries uninitialized memory on Linux, which many servers reject with 400 Bad Request");
    }

    [Fact]
    public async Task Worker_WhenRequestHasNoProxy_RefusesToConvert()
    {
        // Arrange: the caller (ProcessPdfConversionRunner) always sets Proxy to one of the two local proxies -
        // this drives the published worker directly, bypassing that caller, to prove the worker itself - its
        // own last line of defense - refuses a request that somehow reaches it without one, rather than
        // silently rendering with direct network access.
        var workDir = Directory.CreateTempSubdirectory("vc-invoice-pdf-test-");
        try
        {
            var htmlFilePath = Path.Combine(workDir.FullName, "input.html");
            var outputFilePath = Path.Combine(workDir.FullName, "output.pdf");
            var requestFilePath = Path.Combine(workDir.FullName, "request.json");
            await File.WriteAllTextAsync(htmlFilePath, "<html><body>test</body></html>", TestContext.Current.CancellationToken);
            var request = new PdfConversionRequest
            {
                HtmlFilePath = htmlFilePath,
                OutputFilePath = outputFilePath,
                Settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = null },
            };
            await File.WriteAllTextAsync(requestFilePath, JsonSerializer.Serialize(request), TestContext.Current.CancellationToken);

            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = ProcessPdfConversionRunner.ResolveDotNetExecutable(),
                    ArgumentList = { PdfWorkerDllPath, requestFilePath },
                    UseShellExecute = false,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                },
            };

            // Act
            process.Start();
            var stderr = await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);

            // Assert
            process.ExitCode.Should().Be(1, "the worker must refuse rather than render with no proxy set");
            stderr.Should().Contain("Refusing to convert: no Proxy was set on the request.",
                "the refusal must be reported, or an operator sees a missing invoice with no trace of why");
            File.Exists(outputFilePath).Should().BeFalse("no output must ever be written for a refused conversion");
        }
        finally
        {
            Directory.Delete(workDir.FullName, recursive: true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(new byte[0])]
    public void IsEmptyResult_ForNullOrEmptyBytes_ReturnsTrue(byte[] pdfBytes)
    {
        // Act
        var result = PdfWorkerProgram.IsEmptyResult(pdfBytes);

        // Assert: the real wkhtmltopdf binary can't be driven into actually producing this result on demand
        // (tried degenerate settings - 0x0 viewport, negative DPI/font size - it still rendered something every
        // time), so the check itself is exercised directly instead.
        result.Should().BeTrue("a null or 0-byte conversion result is an internal rendering failure wkhtmltopdf " +
            "doesn't surface as an exception, and must be treated as a failure, not written out as an empty invoice");
    }

    [Fact]
    public void IsEmptyResult_ForNonEmptyBytes_ReturnsFalse()
    {
        // Act
        var result = PdfWorkerProgram.IsEmptyResult(new byte[] { 1 });

        // Assert
        result.Should().BeFalse("a conversion that actually produced bytes must not be treated as a failure");
    }

    [Fact]
    public async Task ConvertAsync_WhenCancelledWhileItsOwnWorkerProcessIsAlreadyRunning_KillsItsConnectionToTheNetworkResource()
    {
        // Arrange: waiting for the call's own scoped work directory to appear is not enough proof the worker
        // process is actually running - that directory is created synchronously, before the process is even
        // started, so cancelling right after it appears can race ahead of the process ever starting at all, and
        // would then also be indistinguishable from the already-covered "queued behind the semaphore" case.
        // Waiting for the renderer to actually connect to the dead server proves its worker process is
        // genuinely running and mid-network-call before cancellation ever fires.
        await using var deadServer = DeadHttpServer.Start();
        var runner = new ProcessPdfConversionRunner();
        var hangingHtml = $"<html><body><img src=\"http://127.0.0.1:{deadServer.Port}/\"></body></html>";
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = $"127.0.0.1:{deadServer.Port}" };
        using var liveCts = new CancellationTokenSource();
        var conversion = runner.ConvertAsync(hangingHtml, settings, TimeSpan.FromSeconds(30), liveCts.Token);

        // Act
        await WaitUntilAsync(() => deadServer.HasAnyAcceptedConnection, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        liveCts.Cancel();

        // Assert: must resolve promptly - well under the conversion's own 30-second timeout - or a worker that
        // simply ignores cancellation/killing would still eventually "pass" once that unrelated timeout fires
        // on its own, proving nothing about cancellation actually working.
        var act = async () => await conversion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<OperationCanceledException>(
            "cancelling a conversion whose own worker process has already started must stop it promptly, not " +
            "just eventually via its own unrelated timeout");

        // The worker process's connection to the dead server must actually drop - proof the OS process (and
        // every handle it held, its open socket included) was genuinely torn down, not merely that
        // ConvertAsync's own semaphore slot was released, which Process.Kill() makes happen almost immediately
        // regardless of whether the kill itself actually succeeds in stopping anything.
        await WaitUntilAsync(() => deadServer.IsAnyAcceptedConnectionClosed, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void CleanUpStaleScopedTempDirectories_RemovesOnlyDirectoriesOlderThanTheStaleThreshold()
    {
        // Arrange: an isolated root, never the real system temp folder - this runs concurrently with other
        // tests that create and rely on their own real "vc-invoice-pdf-*" directories directly under the
        // system temp folder, and this method deletes what it finds. Its own name must not itself start with
        // "vc-invoice-pdf-" (unlike its contents, below), or a concurrently-running concurrency-limit test that
        // counts "vc-invoice-pdf-*" directories under the real system temp folder would see it too.
        var isolatedRoot = Directory.CreateTempSubdirectory("vc-cleanup-isolation-test-");
        try
        {
            var staleDirectory = Directory.CreateDirectory(Path.Combine(isolatedRoot.FullName, "vc-invoice-pdf-stale"));
            var freshDirectory = Directory.CreateDirectory(Path.Combine(isolatedRoot.FullName, "vc-invoice-pdf-fresh"));
            Directory.SetLastWriteTimeUtc(staleDirectory.FullName, DateTime.UtcNow - TimeSpan.FromMinutes(10));

            // Act
            ProcessPdfConversionRunner.CleanUpStaleScopedTempDirectories(new LogSpy(), isolatedRoot.FullName, TimeSpan.FromMinutes(5));

            // Assert
            Directory.Exists(staleDirectory.FullName).Should().BeFalse(
                "a directory old enough that no legitimately-still-running conversion could own it must be removed");
            Directory.Exists(freshDirectory.FullName).Should().BeTrue(
                "a directory younger than the staleness threshold may still belong to a conversion genuinely in " +
                "flight on this or another process sharing the same temp folder, and must not be removed");
        }
        finally
        {
            Directory.Delete(isolatedRoot.FullName, recursive: true);
        }
    }

    [Fact]
    public void TryResolveDotNetExecutableFromRuntimeDirectory_ReturnsAnExecutableThatExistsOnDisk()
    {
        // Act
        var candidatePath = ProcessPdfConversionRunner.TryResolveDotNetExecutableFromRuntimeDirectory();

        // Assert: proves the runtime-directory derivation itself is correct on this machine's real install
        // layout - the scenario this exists for (no dotnet on PATH, host process isn't dotnet.exe) can't be
        // simulated here without mutating process-wide state shared with every other concurrently-running test.
        candidatePath.Should().NotBeNull(
            "the current test process's own .NET install must resolve to a real dotnet executable next to " +
            "its shared-runtime folder, or ProcessPdfConversionRunner would fall back to a bare \"dotnet\" that " +
            "depends on PATH under IIS in-process hosting");
        File.Exists(candidatePath).Should().BeTrue($"the resolved path {candidatePath} must point at a file that actually exists");
    }

    private static Process StartHangingProcess()
    {
        var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { HangingProcessDllPath },
                UseShellExecute = false,
                CreateNoWindow = true,
            },
        };
        process.Start();
        return process;
    }

    private static async Task WaitForProcessToExitAsync(Process process, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            // The assertion below reports this as a failure with a clear message, rather than an unrelated OCE.
        }
    }

    private static int CountScopedTempDirectories() => Directory.GetDirectories(Path.GetTempPath(), "vc-invoice-pdf-*").Length;

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var cts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token, cancellationToken);
        while (!condition())
        {
            linkedCts.Token.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(20), linkedCts.Token);
        }
    }
}
