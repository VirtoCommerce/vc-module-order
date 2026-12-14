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
using VirtoCommerce.Platform.Core.Settings;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

public class InvoicePdfGenerationTests
{
    private const string MaliciousHtmlContent =
        "<!DOCTYPE html><html><body>" +
        "<iframe src=\"file:///etc/passwd\"></iframe>" +
        "<img src=\"http://169.254.169.254/latest/meta-data/\" />" +
        "</body></html>";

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
        await controller.Generate(MaliciousHtmlContent);

        // Assert
        capturedDocument.Should().NotBeNull();
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent,
            "the document is never rewritten - including its doctype - the deny-everything proxy below is " +
            "what stops the renderer from ever reaching an external/local reference, whatever tag or CSS " +
            "construct carries it");
        objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access must stay blocked to prevent file disclosure");
        objectSettings.WebSettings.LoadImages.Should().BeTrue("images must stay loadable so the shipped template's embedded data: URI logo still renders; SSRF protection comes from denying the request at the proxy, not from blocking images outright");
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
        await controller.Generate(MaliciousHtmlContent);

        // Assert
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent, "the document is never rewritten regardless of this setting");
        objectSettings.WebSettings.LoadImages.Should().BeTrue("images stay loadable regardless of this setting - it only gates the network proxy below");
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
        await controller.Generate(MaliciousHtmlContent);

        // Assert
        var objectSettings = capturedDocument.Objects[0];
        objectSettings.LoadSettings.Proxy.Should().Be(LocalDenyProxy.Address,
            "explicitly disabling external resources must route through the deny-everything proxy, not the filtering proxy");
    }

    [Fact]
    public async Task GeneratePdf_WhenConversionExceedsConfiguredTimeout_ThrowsTimeoutException()
    {
        // Arrange
        var converterMock = new Mock<IConverter>();
        converterMock
            .Setup(x => x.Convert(It.IsAny<IDocument>()))
            .Returns(() =>
            {
                Thread.Sleep(TimeSpan.FromMilliseconds(500));
                return [];
            });

        var options = new HtmlToPdfOptions { ConversionTimeout = TimeSpan.FromMilliseconds(50) };
        var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: false, defaultValue: false), options);

        // Act
        var act = () => controller.Generate(MaliciousHtmlContent);

        // Assert
        await act.Should().ThrowAsync<TimeoutException>(
            "a stuck conversion must not hang the request forever, since the converter is shared across the whole application");
    }

    private static ISettingsManager CreateSettingsManager(bool? storedValue, object defaultValue)
    {
        var settingsManagerMock = new Mock<ISettingsManager>();
        settingsManagerMock
            .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.InvoicePdfAllowExternalResources.Name, null, null))
            .ReturnsAsync(new ObjectSettingEntry { Value = storedValue, DefaultValue = defaultValue });
        return settingsManagerMock.Object;
    }
}
