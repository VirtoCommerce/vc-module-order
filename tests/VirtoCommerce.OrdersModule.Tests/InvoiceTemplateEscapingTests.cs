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
        private const string MaliciousOrderNumber = "\"><script>alert(1)</script>";

        [Fact]
        public void InvoiceTemplate_OrderFieldsContainHtml_RendersThemEscaped()
        {
            // Arrange
            var templateText = File.ReadAllText(GetInvoiceTemplatePath());
            var template = Template.ParseLiquid(templateText);
            var lineItem = new ScriptObject
            {
                ["name"] = MaliciousLineItemName,
                ["sku"] = "SKU-1",
                ["placed_price"] = 10m,
                ["extended_price"] = 10m,
                ["quantity"] = 1,
            };
            var customerOrder = new ScriptObject
            {
                ["number"] = MaliciousOrderNumber,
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
            var globals = new ScriptObject { ["customer_order"] = customerOrder };
            var context = new LiquidTemplateContext();
            context.PushGlobal(globals);

            // Act
            var renderedHtml = template.Render(context);

            // Assert
            template.HasErrors.Should().BeFalse();
            renderedHtml.Should().NotContain(MaliciousLineItemName);
            renderedHtml.Should().NotContain(MaliciousOrderNumber);
            renderedHtml.Should().Contain(System.Net.WebUtility.HtmlEncode(MaliciousLineItemName));
            renderedHtml.Should().Contain(System.Net.WebUtility.HtmlEncode(MaliciousOrderNumber));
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
