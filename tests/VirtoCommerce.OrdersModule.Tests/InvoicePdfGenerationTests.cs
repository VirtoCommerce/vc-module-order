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
            objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent);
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
            objectSettings.LoadSettings.Proxy.Should().Be("none", "wkhtmltopdf's own keyword for a direct connection - a value the platform can actually store and read back, unlike an empty string");
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access is never configurable and must stay blocked regardless of the network switch");
            objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution is never configurable and must stay disabled regardless of the network switch");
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
