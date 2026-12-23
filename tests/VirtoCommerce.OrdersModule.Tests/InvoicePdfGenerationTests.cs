using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

// See InvoicePdfLogoRenderingTests for why this class joins the same collection.
[Collection("InvoicePdfPipeline")]
public class InvoicePdfGenerationTests
{
    private const string MaliciousHtmlContent =
        "<!DOCTYPE html><html><body>" +
        "<iframe src=\"file:///etc/passwd\"></iframe>" +
        "<img src=\"http://169.254.169.254/latest/meta-data/\" />" +
        "</body></html>";

    // ORDER-01

    [Fact]
    public async Task GeneratePdf_WithNoStoredSetting_FallsBackToSecureDescriptorDefault()
    {
        // Arrange
        PdfConversionSettings capturedSettings = null;
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(MaliciousHtmlContent, It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<string, PdfConversionSettings, TimeSpan, CancellationToken>((_, settings, _, _) => capturedSettings = settings)
            .ReturnsAsync([]);

        var descriptor = ModuleConstants.Settings.General.InvoicePdfAllowExternalResources;
        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: null, defaultValue: descriptor.DefaultValue));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        capturedSettings.Should().NotBeNull();
        capturedSettings.Proxy.Should().Be(LocalDenyProxy.Address,
            "every outbound request must be routed through the deny-everything proxy by default, not the filtering proxy, a dead address or no proxy at all");
    }

    [Fact]
    public async Task GeneratePdf_WithAllowExternalResourcesEnabled_RoutesThroughFilteringProxy()
    {
        // Arrange
        PdfConversionSettings capturedSettings = null;
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(MaliciousHtmlContent, It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<string, PdfConversionSettings, TimeSpan, CancellationToken>((_, settings, _, _) => capturedSettings = settings)
            .ReturnsAsync([]);

        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: true, defaultValue: false));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        capturedSettings.Proxy.Should().Be(LocalFilteringProxy.Address,
            "enabling external resources must route through the filtering proxy, not the deny-everything proxy");
    }

    [Fact]
    public async Task GeneratePdf_WithAllowExternalResourcesExplicitlyDisabled_RoutesThroughDenyProxy()
    {
        // Arrange
        PdfConversionSettings capturedSettings = null;
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(MaliciousHtmlContent, It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<string, PdfConversionSettings, TimeSpan, CancellationToken>((_, settings, _, _) => capturedSettings = settings)
            .ReturnsAsync([]);

        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: false, defaultValue: true));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        capturedSettings.Proxy.Should().Be(LocalDenyProxy.Address,
            "explicitly disabling external resources must route through the deny-everything proxy, not the filtering proxy");
    }

    [Fact]
    public async Task GeneratePdf_PassesConfiguredLayoutSettingsAndTimeoutToRunner()
    {
        // Arrange
        PdfConversionSettings capturedSettings = null;
        TimeSpan capturedTimeout = default;
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(MaliciousHtmlContent, It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<string, PdfConversionSettings, TimeSpan, CancellationToken>((_, settings, timeout, _) =>
            {
                capturedSettings = settings;
                capturedTimeout = timeout;
            })
            .ReturnsAsync([]);

        var options = new HtmlToPdfOptions
        {
            PaperSize = "Letter",
            ViewportSize = "1024x768",
            DPI = 150,
            DefaultEncoding = "iso-8859-1",
            MinimumFontSize = 12,
            ConversionTimeout = TimeSpan.FromMinutes(3),
        };
        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), options);

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        capturedSettings.PaperSize.Should().Be(options.PaperSize);
        capturedSettings.ViewportSize.Should().Be(options.ViewportSize);
        capturedSettings.DPI.Should().Be(options.DPI);
        capturedSettings.DefaultEncoding.Should().Be(options.DefaultEncoding);
        capturedSettings.MinimumFontSize.Should().Be(options.MinimumFontSize);
        capturedTimeout.Should().Be(options.ConversionTimeout);
    }

    [Fact]
    public async Task GeneratePdf_WhenRunnerTimesOut_PropagatesTimeoutExceptionImmediately()
    {
        // Arrange
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(It.IsAny<string>(), It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("PDF generation did not complete within 00:00:00.0500000."));

        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false));

        // Act
        var act = () => controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<TimeoutException>(
            "a conversion the runner had to kill on timeout must still fail the request, not be hidden behind a generic error");
    }

    [Fact]
    public async Task GeneratePdf_WhenRunnerFails_PropagatesFailure()
    {
        // Arrange
        var runnerMock = new Mock<IPdfConversionRunner>();
        runnerMock
            .Setup(x => x.ConvertAsync(It.IsAny<string>(), It.IsAny<PdfConversionSettings>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("PDF generation failed (exit code 1): boom"));

        var controller = CreateController(runnerMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false));

        // Act
        var act = () => controller.GeneratePdf(MaliciousHtmlContent, TestContext.Current.CancellationToken);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>(
            "a worker process that exits with a non-zero code must still fail the request");
    }
}
