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
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromMilliseconds(200));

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
        var completedInTime = await ProcessPdfConversionRunner.WaitForExitOrKillAsync(process, TimeSpan.FromSeconds(30));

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
        var settings = new PdfConversionSettings { PaperSize = "A4", ViewportSize = "1024x768", DefaultEncoding = "utf-8" };

        // Act
        var hangingConversion = runner.ConvertAsync(hangingHtml, settings, TimeSpan.FromMilliseconds(500));
        var fastConversion = runner.ConvertAsync(fastHtml, settings, TimeSpan.FromSeconds(30));
        var timeoutGuard = Task.Delay(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);
        var fastConversionCompletedFirst = await Task.WhenAny(fastConversion, timeoutGuard) == fastConversion;

        // Assert
        fastConversionCompletedFirst.Should().BeTrue(
            "a conversion stuck on a dead external resource must not hold up an unrelated, fast conversion");
        (await fastConversion).Should().NotBeEmpty();
        var hangingAct = () => hangingConversion;
        await hangingAct.Should().ThrowAsync<TimeoutException>(
            "the hanging conversion must still fail on its own timeout, even though it no longer blocks anyone else");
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
