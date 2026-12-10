using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests
{
    public class InvoicePdfGenerationTests
    {
        private const string MaliciousHtmlContent =
            "<html><body>" +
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
            objectSettings.HtmlContent.Should().NotContain("file:///etc/passwd",
                "every external-resource reference must be stripped before rendering, not just <img> - leaving " +
                "it to a proxy backstop would hang the conversion on a network that drops rather than refuses it");
            objectSettings.HtmlContent.Should().NotContain("169.254.169.254",
                "an external image source must be stripped before rendering rather than left for a proxy to block");
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access must stay blocked to prevent file disclosure");
            objectSettings.WebSettings.LoadImages.Should().BeTrue("images must stay loadable so the shipped template's embedded data: URI logo still renders; SSRF protection comes from stripping external references below, not from blocking images outright");
            objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution must stay disabled to reduce script-based SSRF/exfiltration");
            objectSettings.LoadSettings.Proxy.Should().Be("none", "a proxy is no longer the SSRF backstop - every external reference is stripped before rendering instead, so there's nothing left for a dead proxy to hang on");
        }

        [Fact]
        public async Task GeneratePdf_WithAllowExternalResourcesEnabled_OpensNetworkButKeepsJavascriptAndLocalFilesBlocked()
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
            objectSettings.WebSettings.LoadImages.Should().BeTrue("images stay loadable regardless of this setting - it only gates the network proxy below");
            objectSettings.LoadSettings.Proxy.Should().Be("none", "wkhtmltopdf's own keyword for a direct connection");
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access is never configurable and must stay blocked regardless of the network switch");
            objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution is never configurable and must stay disabled regardless of the network switch");
        }

        [Fact]
        public async Task GeneratePdf_WithExternalImageAndSecureDefault_StripsImageSourceInsteadOfLoadingIt()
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
            const string htmlWithExternalImage = "<html><body><img alt=\"logo\" src=\"https://example.com/logo.png\"></body></html>";

            // Act
            await controller.Generate(htmlWithExternalImage);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().NotContain("https://example.com/logo.png",
                "an external image must be stripped before rendering - leaving it for the unreachable proxy to " +
                "block instead would hang the conversion for minutes rather than skip it instantly");
            objectSettings.HtmlContent.Should().Contain("alt=\"logo\"",
                "only the src must be removed, the rest of the tag stays intact");
        }

        [Fact]
        public async Task GeneratePdf_WithEmbeddedDataImageAndSecureDefault_KeepsImageSource()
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
            const string htmlWithEmbeddedImage = "<html><body><img src=\"data:image/png;base64,AAAA\"></body></html>";

            // Act
            await controller.Generate(htmlWithEmbeddedImage);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().Contain("data:image/png;base64,AAAA",
                "an embedded data: image never touches the network, so it must render regardless of this setting");
        }

        [Fact]
        public async Task GeneratePdf_WithExternalImageAndAllowExternalResourcesEnabled_KeepsImageSource()
        {
            // Arrange
            HtmlToPdfDocument capturedDocument = null;
            var converterMock = new Mock<IConverter>();
            converterMock
                .Setup(x => x.Convert(It.IsAny<IDocument>()))
                .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
                .Returns([]);

            var controller = CreateController(converterMock.Object, CreateSettingsManager(storedValue: true, defaultValue: false));
            const string htmlWithExternalImage = "<html><body><img src=\"https://example.com/logo.png\"></body></html>";

            // Act
            await controller.Generate(htmlWithExternalImage);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().Contain("https://example.com/logo.png",
                "with external resources explicitly allowed, the store administrator has opted into the renderer " +
                "actually fetching them - stripping it here would silently defeat that choice");
        }

        [Theory]
        [InlineData("<iframe src=\"https://example.com/evil\"></iframe>", "src")]
        [InlineData("<link rel=\"stylesheet\" href=\"https://example.com/evil.css\">", "href")]
        [InlineData("<script src=\"https://example.com/evil.js\"></script>", "src")]
        [InlineData("<video src=\"https://example.com/evil.mp4\"></video>", "src")]
        [InlineData("<object data=\"https://example.com/evil.pdf\"></object>", "data")]
        public async Task GeneratePdf_WithNonImageExternalReferenceAndSecureDefault_StripsIt(string html, string attribute)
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
            await controller.Generate($"<html><body>{html}</body></html>");

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().NotContain("example.com",
                $"a non-<img> external reference ({attribute} on this tag) must be stripped too, not just <img> src");
        }

        [Fact]
        public async Task GeneratePdf_WithExternalCssUrlAndSecureDefault_StripsStyleAttributeUrl()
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
            const string html = "<html><body><div style=\"background-image: url(https://example.com/evil.png)\"></div></body></html>";

            // Act
            await controller.Generate(html);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().NotContain("example.com",
                "a CSS url() in an inline style attribute is an external reference too and must be stripped");
        }

        [Fact]
        public async Task GeneratePdf_WithExternalFontFaceAndSecureDefault_StripsStyleBlockUrl()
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
            const string html = "<html><head><style>@font-face { font-family: 'x'; src: url(https://example.com/evil.woff); }</style></head><body></body></html>";

            // Act
            await controller.Generate(html);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().NotContain("example.com",
                "an @font-face url() inside a <style> block is an external reference too and must be stripped");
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
}
