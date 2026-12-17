using System;
using System.Threading;
using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

// Every class that touches GeneratePdf's shared static _conversionGate, or LocalDenyProxy/LocalFilteringProxy's
// static _logger, must join this collection: xUnit runs different collections in parallel by default, and one
// class's test reassigning or holding that static state would make another class's assertion pass or fail for
// the wrong reason.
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
        HtmlToPdfDocument capturedDocument = null;
        var converterMock = new Mock<IConverter>();
        converterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
            .Returns([]);

        var descriptor = ModuleConstants.Settings.General.InvoicePdfAllowExternalResources;
        var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: null, defaultValue: descriptor.DefaultValue));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent);

        // Assert
        capturedDocument.Should().NotBeNull();
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent,
            "the document is never rewritten - the deny-everything proxy below is what stops the renderer " +
            "from ever reaching an external/local reference, whatever tag or CSS construct carries it");
        objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access must stay blocked to prevent file disclosure");
        objectSettings.WebSettings.LoadImages.Should().NotBe(false, "images must stay loadable so the shipped template's embedded data: URI logo still renders; SSRF protection comes from denying the request at the proxy, not from blocking images outright - left unset here on purpose, since the renderer's own default is to load them");
        objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution must stay disabled to reduce script-based SSRF/exfiltration");
        objectSettings.LoadSettings.Proxy.Should().Be(LocalDenyProxy.Address,
            "every outbound request must be routed through the deny-everything proxy by default, not the filtering proxy, a dead address or no proxy at all");
    }

    [Fact]
    public async Task GeneratePdf_WithAllowExternalResourcesEnabled_RoutesThroughFilteringProxyAndKeepsJavascriptAndLocalFilesBlocked()
    {
        // Arrange
        HtmlToPdfDocument capturedDocument = null;
        var converterMock = new Mock<IConverter>();
        converterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
            .Returns([]);

        var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: true, defaultValue: false));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent);

        // Assert
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent, "the document is never rewritten regardless of this setting");
        objectSettings.WebSettings.LoadImages.Should().NotBe(false, "images stay loadable regardless of this setting - it only gates the network proxy below");
        objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access is never configurable and must stay blocked regardless of the network switch");
        objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution is never configurable and must stay disabled regardless of the network switch");
        objectSettings.LoadSettings.Proxy.Should().Be(LocalFilteringProxy.Address,
            "enabling external resources must route through the filtering proxy, not the deny-everything proxy");
    }

    [Fact]
    public async Task GeneratePdf_WithAllowExternalResourcesExplicitlyDisabled_RoutesThroughDenyProxy()
    {
        // Arrange
        HtmlToPdfDocument capturedDocument = null;
        var converterMock = new Mock<IConverter>();
        converterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
            .Returns([]);

        var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: true));

        // Act
        await controller.GeneratePdf(MaliciousHtmlContent);

        // Assert
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.LoadSettings.Proxy.Should().Be(LocalDenyProxy.Address,
            "explicitly disabling external resources must route through the deny-everything proxy, not the filtering proxy");
    }

    [Fact]
    public async Task GeneratePdf_WhenConversionExceedsConfiguredTimeout_ThrowsTimeoutException()
    {
        // Arrange: a ManualResetEventSlim instead of Thread.Sleep - the mocked conversion blocks until the
        // assertions below release it, so nothing keeps running once the test ends, deterministically.
        using var releaseConversion = new ManualResetEventSlim(initialState: false);
        var converterMock = new Mock<IConverter>();
        converterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Returns(() =>
            {
                releaseConversion.Wait(TimeSpan.FromSeconds(5));
                return [];
            });

        var options = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromMilliseconds(50) };
        var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), options);

        // Act
        var act = () => controller.GeneratePdf(MaliciousHtmlContent);

        // Assert
        await act.Should().ThrowAsync<TimeoutException>(
            "a stuck conversion must not hang the request forever, since the converter is shared across the whole application");
        releaseConversion.Set();
    }

    [Fact]
    public async Task GeneratePdf_WhenAnotherConversionHoldsTheSharedGate_TimesOutWithoutReachingTheConverter()
    {
        // Arrange: occupy the shared conversion gate with a slow first call, then prove a second, short-timeout
        // call fails before ever reaching its own converter - it must not sit queued behind the first one.
        using var firstConversionStarted = new ManualResetEventSlim(initialState: false);
        using var releaseFirstConversion = new ManualResetEventSlim(initialState: false);
        var firstConverterMock = new Mock<IConverter>();
        firstConverterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Returns(() =>
            {
                firstConversionStarted.Set();
                releaseFirstConversion.Wait(TimeSpan.FromSeconds(5));
                return [];
            });
        var firstOptions = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromSeconds(5) };
        var firstController = CreateController(firstConverterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), firstOptions);
        var firstCall = firstController.GeneratePdf(MaliciousHtmlContent);
        firstConversionStarted.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
            .Should().BeTrue("the first conversion must actually have started for this test to prove anything");

        var secondConverterMock = new Mock<IConverter>();
        var secondOptions = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromMilliseconds(50) };
        var secondController = CreateController(secondConverterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), secondOptions);

        // Act
        var act = () => secondController.GeneratePdf(MaliciousHtmlContent);

        // Assert
        await act.Should().ThrowAsync<TimeoutException>(
            "a caller that cannot get a turn within its own timeout must fail immediately, not wait queued behind another conversion");
        secondConverterMock.Verify(x => x.Convert(It.IsAny<IDocument>()), Times.Never,
            "a timed-out caller must never reach the shared converter at all - it never gets a turn to call Convert");

        releaseFirstConversion.Set();
        await firstCall;
    }

    [Fact]
    public async Task GeneratePdf_WhenFirstCallerTimesOutButConversionKeepsRunning_GateStaysHeldForASecondCaller()
    {
        // Arrange: the first caller's own wait gives up quickly, but its mocked conversion - like a stuck
        // native call would - keeps running in the background until the test releases it below. The shared
        // gate must stay held until that conversion actually finishes, not just until the first caller stops
        // waiting for it, or a second caller would wrongly get a turn while the converter is still busy.
        using var firstConversionStarted = new ManualResetEventSlim(initialState: false);
        using var releaseFirstConversion = new ManualResetEventSlim(initialState: false);
        var firstConverterMock = new Mock<IConverter>();
        firstConverterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Returns(() =>
            {
                firstConversionStarted.Set();
                releaseFirstConversion.Wait(TimeSpan.FromSeconds(5));
                return [];
            });
        var firstOptions = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromMilliseconds(50) };
        var firstController = CreateController(firstConverterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), firstOptions);

        var firstAct = () => firstController.GeneratePdf(MaliciousHtmlContent);
        await firstAct.Should().ThrowAsync<TimeoutException>(
            "the first caller's own wait must not outlive its configured timeout, even though its conversion keeps running");
        firstConversionStarted.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)
            .Should().BeTrue("the first conversion must actually have started for this test to prove anything");

        var secondConverterMock = new Mock<IConverter>();
        var secondOptions = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromMilliseconds(50) };
        var secondController = CreateController(secondConverterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), secondOptions);

        // Act
        var secondAct = () => secondController.GeneratePdf(MaliciousHtmlContent);

        // Assert
        await secondAct.Should().ThrowAsync<TimeoutException>(
            "the gate must still be held by the first, still-running conversion, so a second caller cannot get a turn either");
        secondConverterMock.Verify(x => x.Convert(It.IsAny<IDocument>()), Times.Never,
            "a second caller must never reach the shared converter while the first conversion still occupies it, " +
            "even though the first caller already gave up waiting for its own turn");

        releaseFirstConversion.Set();
        await Task.Delay(TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken);
    }
}
