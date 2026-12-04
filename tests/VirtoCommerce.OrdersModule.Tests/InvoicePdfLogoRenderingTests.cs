using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Scriban;
using Scriban.Runtime;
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
    public partial class InvoicePdfLogoRenderingTests
    {
        // Exact pixel size of the shipped template's embedded logo. Anchored on dimensions rather than a
        // generic "/Image" substring (which also matches unrelated keys like "/ImageMask") so a missing
        // logo fails the test instead of passing by coincidence. wkhtmltopdf may place /Width and /Height
        // on the same line or separate lines depending on stream formatting, hence the regex.
        [GeneratedRegex(@"/Width\s+205\s*\r?\n?\s*/Height\s+42", RegexOptions.Singleline)]
        private static partial Regex EmbeddedLogoImageObjectPattern();

        [Theory]
        [InlineData(false)] // secure default: network blocked
        [InlineData(true)]  // AllowExternalResources enabled: network allowed
        public async Task GeneratePdf_RegardlessOfAllowExternalResources_StillRendersEmbeddedLogo(bool allowExternalResources)
        {
            // Arrange: goes through the real controller method so this fails if LoadImages is ever re-tied to the setting.
            var converter = new BasicConverter(new PdfTools());
            var controller = CreateController(converter, CreateSettingsManager(allowExternalResources));

            // Act
            var pdfBytes = await controller.Generate(RenderInvoiceHtml());

            // Assert
            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
                "the embedded data: URI logo must render regardless of the AllowExternalResources setting, " +
                "since it never touches the network");
        }

        private static ISettingsManager CreateSettingsManager(bool allowExternalResources)
        {
            var settingsManagerMock = new Mock<ISettingsManager>();
            settingsManagerMock
                .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.InvoicePdfAllowExternalResources.Name, null, null))
                .ReturnsAsync(new ObjectSettingEntry { Value = allowExternalResources, DefaultValue = false });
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

        private static string RenderInvoiceHtml([CallerFilePath] string testFilePath = "")
        {
            var templatePath = GetInvoiceTemplatePath(testFilePath);
            var templateText = File.ReadAllText(templatePath);
            var template = Template.ParseLiquid(templateText);

            var lineItem = new ScriptObject
            {
                ["name"] = "Sample product",
                ["sku"] = "SKU-1",
                ["placed_price"] = 10m,
                ["extended_price"] = 10m,
                ["quantity"] = 1,
            };
            var customerOrder = new ScriptObject
            {
                ["number"] = "CO0001",
                ["status"] = "New",
                ["currency"] = "USD",
                ["created_date"] = "2026-01-01",
                ["shipping_total"] = 0m,
                ["fee_total"] = 0m,
                ["sub_total"] = 10m,
                ["tax_total"] = 0m,
                ["total"] = 10m,
                ["items"] = new List<ScriptObject> { lineItem },
            };
            var context = new LiquidTemplateContext();
            context.PushGlobal(new ScriptObject { ["customer_order"] = customerOrder });
            return template.Render(context);
        }

        private static string GetInvoiceTemplatePath(string testFilePath)
        {
            var testProjectDirectory = Path.GetDirectoryName(testFilePath)!;
            return Path.GetFullPath(Path.Combine(
                testProjectDirectory,
                "..", "..",
                "src", "VirtoCommerce.OrdersModule.Web", "NotificationTemplates", "InvoiceEmailNotification_body.html"));
        }
    }
}
