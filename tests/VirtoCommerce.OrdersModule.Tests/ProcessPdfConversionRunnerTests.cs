using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public class ProcessPdfConversionRunnerTests
{
    private static readonly string HangingProcessDllPath = Path.Combine(AppContext.BaseDirectory, "HangingTestProcess", "HangingTestProcess.dll");

    [Fact]
    public async Task WaitForExitOrKillAsync_WhenProcessNeverReturns_KillsAndReportsTimeout()
    {
        // Arrange
        using var process = StartHangingProcess();

        // Act
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);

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
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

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
    public async Task ConvertAsync_WhenConcurrencyLimitIsReached_QueuedCallRespectsCancellationWithoutRunning()
    {
        // Arrange
        await using var deadServer = DeadHttpServer.Start();
        var runner = new ProcessPdfConversionRunner(maxConcurrentConversions: 1);
        var hangingHtml = $"<html><body><img src=\"http://127.0.0.1:{deadServer.Port}/\"></body></html>";
        // Proxy is required (the worker now refuses to render without one). Pointing it at the dead server too
        // keeps the hang: it accepts the connection and never responds, same as a direct request would.
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8", Proxy = $"127.0.0.1:{deadServer.Port}" };
        var firstConversion = runner.ConvertAsync(hangingHtml, settings, TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        // Act
        var stopwatch = Stopwatch.StartNew();
        var queuedAct = () => runner.ConvertAsync("<html><body>fast</body></html>", settings, TimeSpan.FromSeconds(30), new CancellationToken(canceled: true));

        // Assert
        await queuedAct.Should().ThrowAsync<OperationCanceledException>(
            "a second conversion queued behind MaxConcurrentConversions=1 must respect its own cancellation instead " +
            "of waiting for the slot the hanging conversion is still holding");
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(500),
            "an already-cancelled token must be honored by the semaphore wait itself, not only once a worker " +
            "process has already been started for this call - starting a process takes far longer than this");
        var firstAct = () => firstConversion;
        await firstAct.Should().ThrowAsync<TimeoutException>(
            "the first conversion must still fail on its own timeout, unaffected by the second call's cancellation");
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
}
