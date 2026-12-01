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
        public void GeneratePdf_WithDefaultOptions_BlocksLocalFileAccessAndRemoteContent()
        {
            // Arrange
            HtmlToPdfDocument capturedDocument = null;
            var converterMock = new Mock<IConverter>();
            converterMock
                .Setup(x => x.Convert(It.IsAny<IDocument>()))
                .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
                .Returns([]);

            var controller = CreateController(converterMock.Object, new HtmlToPdfOptions());

            // Act
            controller.GeneratePdfMock(MaliciousHtmlContent);

            // Assert
            capturedDocument.Should().NotBeNull();
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.HtmlContent.Should().Be(MaliciousHtmlContent);
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().BeTrue("local file access must stay blocked to prevent file disclosure");
            objectSettings.WebSettings.LoadImages.Should().BeFalse("remote image loading must stay disabled to prevent SSRF");
            objectSettings.WebSettings.EnableJavascript.Should().BeFalse("JavaScript execution must stay disabled to reduce script-based SSRF/exfiltration");
            objectSettings.LoadSettings.Proxy.Should().NotBeNullOrEmpty("outbound requests must be routed through an unreachable proxy to block SSRF via non-image elements (e.g. iframe, CSS url())");
        }

        [Fact]
        public void GeneratePdf_WithNonDefaultOptions_PassesThemToConverter()
        {
            // Arrange
            HtmlToPdfDocument capturedDocument = null;
            var converterMock = new Mock<IConverter>();
            converterMock
                .Setup(x => x.Convert(It.IsAny<IDocument>()))
                .Callback<IDocument>(doc => capturedDocument = (HtmlToPdfDocument)doc)
                .Returns([]);

            var options = new HtmlToPdfOptions
            {
                BlockLocalFileAccess = false,
                LoadImages = true,
                EnableJavascript = true,
                Proxy = string.Empty,
            };

            var controller = CreateController(converterMock.Object, options);

            // Act
            controller.GeneratePdfMock(MaliciousHtmlContent);

            // Assert
            var objectSettings = capturedDocument.Objects[0];
            objectSettings.LoadSettings.BlockLocalFileAccess.Should().Be(options.BlockLocalFileAccess);
            objectSettings.WebSettings.LoadImages.Should().Be(options.LoadImages);
            objectSettings.WebSettings.EnableJavascript.Should().Be(options.EnableJavascript);
            objectSettings.LoadSettings.Proxy.Should().Be(options.Proxy);
        }

        private static OrderModuleControllerMock CreateController(IConverter converter, HtmlToPdfOptions htmlToPdfOptions)
        {
            return new OrderModuleControllerMock(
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
                Options.Create(htmlToPdfOptions),
                Options.Create(new OutputJsonSerializerSettings()),
                Mock.Of<FluentValidation.IValidator<CustomerOrder>>(),
                Mock.Of<ISettingsManager>(),
                Mock.Of<IPaymentRequestConverter>(),
                Mock.Of<ICustomerOrderPaymentService>());
        }

        private sealed class OrderModuleControllerMock(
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
            public byte[] GeneratePdfMock(string htmlContent)
            {
                return GeneratePdf(htmlContent);
            }
        }
    }
}
