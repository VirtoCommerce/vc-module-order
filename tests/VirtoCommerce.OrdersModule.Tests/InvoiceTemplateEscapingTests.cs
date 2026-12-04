using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Scriban;
using Scriban.Runtime;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    public class InvoiceTemplateEscapingTests
    {
        private const string MaliciousLineItemName = "<img src=\"http://169.254.169.254/\">";
        private const string MaliciousLineItemSku = "\"><script>alert('sku')</script>";
        private const string MaliciousOrderNumber = "\"><script>alert(1)</script>";
        private const string MaliciousOrderStatus = "<script>alert('status')</script>";
        private const string MaliciousOrderCurrency = "<script>alert('currency')</script>";

        private static readonly string[] MaliciousValues =
        [
            MaliciousLineItemName,
            MaliciousLineItemSku,
            MaliciousOrderNumber,
            MaliciousOrderStatus,
            MaliciousOrderCurrency,
        ];

        [Fact]
        public void InvoiceTemplate_OrderFieldsContainHtml_RendersThemEscaped()
        {
            // Arrange
            var templateText = File.ReadAllText(GetInvoiceTemplatePath());
            var template = Template.ParseLiquid(templateText);
            var lineItem = new ScriptObject
            {
                ["name"] = MaliciousLineItemName,
                ["sku"] = MaliciousLineItemSku,
                ["placed_price"] = 10m,
                ["extended_price"] = 10m,
                ["quantity"] = 1,
            };
            var customerOrder = new ScriptObject
            {
                ["number"] = MaliciousOrderNumber,
                ["status"] = MaliciousOrderStatus,
                ["currency"] = MaliciousOrderCurrency,
                ["created_date"] = "2026-01-01",
                ["shipping_total"] = 0m,
                ["fee_total"] = 0m,
                ["sub_total"] = 10m,
                ["tax_total"] = 0m,
                ["total"] = 10m,
                ["items"] = new List<ScriptObject> { lineItem },
            };
            var globals = new ScriptObject { ["customer_order"] = customerOrder };
            var context = new LiquidTemplateContext();
            context.PushGlobal(globals);

            // Act
            var renderedHtml = template.Render(context);

            // Assert
            template.HasErrors.Should().BeFalse();
            foreach (var maliciousValue in MaliciousValues)
            {
                renderedHtml.Should().NotContain(maliciousValue);
                renderedHtml.Should().Contain(System.Net.WebUtility.HtmlEncode(maliciousValue));
            }
        }

        private static string GetInvoiceTemplatePath([CallerFilePath] string testFilePath = "")
        {
            var testProjectDirectory = Path.GetDirectoryName(testFilePath)!;
            return Path.GetFullPath(Path.Combine(
                testProjectDirectory,
                "..", "..",
                "src", "VirtoCommerce.OrdersModule.Web", "NotificationTemplates", "InvoiceEmailNotification_body.html"));
        }
    }
}
