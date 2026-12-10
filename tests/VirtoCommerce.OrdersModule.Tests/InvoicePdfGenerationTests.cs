using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CartModule.Core.Services;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.NotificationsModule.Core.Services;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.ChangeLog;
using VirtoCommerce.Platform.Core.Json;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;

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
            objectSettings.HtmlContent.Should().Contain("<iframe src=\"file:///etc/passwd\"></iframe>",
                "non-image elements are left to the renderer's own BlockLocalFileAccess/proxy hardening below");
            objectSettings.HtmlContent.Should().NotContain("169.254.169.254",
                "an external image source must be stripped before rendering rather than left for the unreachable " +
                "proxy to block, since a refused proxy connection isn't instant and would hang the conversion");
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access must stay blocked to prevent file disclosure");
            objectSettings.WebSettings.LoadImages.Should().BeTrue("images must stay loadable so the shipped template's embedded data: URI logo still renders; SSRF protection comes from the unreachable proxy below, not from blocking images outright");
            objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution must stay disabled to reduce script-based SSRF/exfiltration");
            objectSettings.LoadSettings.Proxy.Should().Be("127.0.0.1:1", "outbound requests must be routed through an unreachable proxy to block SSRF via non-image elements (e.g. iframe, CSS url())");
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

        private static ISettingsManager CreateSettingsManager(bool? storedValue, object defaultValue)
        {
            var settingsManagerMock = new Mock<ISettingsManager>();
            settingsManagerMock
                .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.InvoicePdfAllowExternalResources.Name, null, null))
                .ReturnsAsync(new ObjectSettingEntry { Value = storedValue, DefaultValue = defaultValue });
            return settingsManagerMock.Object;
        }

        private static TestableOrderModuleController CreateController(IConverter converter, ISettingsManager settingsManager)
        {
            return new TestableOrderModuleController(
                Mock.Of<ICustomerOrderService>(),
                Mock.Of<ICustomerOrderSearchService>(),
                Mock.Of<ICustomerOrderDataProtectionService>(),
                Mock.Of<IStoreService>(),
                Mock.Of<ITenantUniqueNumberGenerator>(),
                Mock.Of<IPlatformMemoryCache>(),
                Mock.Of<ICustomerOrderStatisticService>(),
                Mock.Of<ICustomerOrderBuilder>(),
                Mock.Of<IShoppingCartService>(),
                Mock.Of<IChangeLogSearchService>(),
                Mock.Of<INotificationTemplateRenderer>(),
                Mock.Of<INotificationSearchService>(),
                Mock.Of<ICustomerOrderTotalsCalculator>(),
                Mock.Of<IAuthorizationService>(),
                converter,
                Mock.Of<IConfiguration>(),
                Options.Create(new HtmlToPdfOptions()),
                Options.Create(new OutputJsonSerializerSettings()),
                Mock.Of<FluentValidation.IValidator<CustomerOrder>>(),
                settingsManager,
                Mock.Of<IPaymentRequestConverter>(),
                Mock.Of<ICustomerOrderPaymentService>());
        }

        private sealed class TestableOrderModuleController(
            ICustomerOrderService customerOrderService,
            ICustomerOrderSearchService searchService,
            ICustomerOrderDataProtectionService customerOrderDataProtectionService,
            IStoreService storeService,
            ITenantUniqueNumberGenerator numberGenerator,
            IPlatformMemoryCache platformMemoryCache,
            ICustomerOrderStatisticService customerOrderStatisticService,
            ICustomerOrderBuilder customerOrderBuilder,
            IShoppingCartService cartService,
            IChangeLogSearchService changeLogSearchService,
            INotificationTemplateRenderer notificationTemplateRenderer,
            INotificationSearchService notificationSearchService,
            ICustomerOrderTotalsCalculator totalsCalculator,
            IAuthorizationService authorizationService,
            IConverter converter,
            IConfiguration configuration,
            IOptions<HtmlToPdfOptions> htmlToPdfOptions,
            IOptions<OutputJsonSerializerSettings> outputJsonSerializerSettings,
            FluentValidation.IValidator<CustomerOrder> customerOrderValidator,
            ISettingsManager settingsManager,
            IPaymentRequestConverter paymentRequestConverter,
            ICustomerOrderPaymentService customerOrderPaymentService)
            : OrderModuleController(
                customerOrderService,
                searchService,
                customerOrderDataProtectionService,
                storeService,
                numberGenerator,
                platformMemoryCache,
                customerOrderStatisticService,
                customerOrderBuilder,
                cartService,
                changeLogSearchService,
                notificationTemplateRenderer,
                notificationSearchService,
                totalsCalculator,
                authorizationService,
                converter,
                configuration,
                htmlToPdfOptions,
                outputJsonSerializerSettings,
                customerOrderValidator,
                settingsManager,
                paymentRequestConverter,
                customerOrderPaymentService)
        {
            public Task<byte[]> Generate(string htmlContent)
            {
                return GeneratePdf(htmlContent);
            }
        }
    }
}
