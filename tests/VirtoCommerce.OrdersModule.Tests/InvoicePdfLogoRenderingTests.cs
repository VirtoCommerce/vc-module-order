using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Moq;
using Scriban;
using Scriban.Runtime;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests
{
    public partial class InvoicePdfLogoRenderingTests
    {
        [GeneratedRegex(@"/Width\s+205\s*\r?\n?\s*/Height\s+42", RegexOptions.Singleline)]
        private static partial Regex EmbeddedLogoImageObjectPattern();

        [Fact]
        public async Task GeneratePdf_RegardlessOfAllowExternalResources_StillRendersEmbeddedLogoAndDeniesMetaRefreshBypass()
        {
            // Arrange: a second real PdfTools() instance anywhere in the process crashes or hangs it, so all
            // three real conversions below share one converter and run in this one test method.
            var converter = new BasicConverter(new PdfTools());

            // Act / Assert
            await AssertEmbeddedLogoRenders(converter, allowExternalResources: false);
            await AssertEmbeddedLogoRenders(converter, allowExternalResources: true);
            await AssertMetaRefreshRedirectIsDenied(converter);
        }

        private static async Task AssertEmbeddedLogoRenders(IConverter converter, bool allowExternalResources)
        {
            var controller = CreateController(converter, CreateSettingsManager(allowExternalResources));
            var pdfBytes = await controller.Generate(RenderInvoiceHtml());

            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
                "the embedded data: URI logo must render regardless of the AllowExternalResources setting, " +
                "since it never touches the network");
        }

        private static async Task AssertMetaRefreshRedirectIsDenied(IConverter converter)
        {
            await using var server = RecordingHttpServer.Start();
            var targetUrl = $"http://127.0.0.1:{server.Port}/evil";
            var html = $"<!DOCTYPE html><html><body><meta http-equiv=\"refresh\" content=\"0;url={targetUrl}\"></body></html>";
            var controller = CreateController(converter, CreateSettingsManager(allowExternalResources: false));

            await controller.Generate(html);

            server.WasHit.Should().BeFalse(
                "a <meta http-equiv=\"refresh\"> redirect must be denied at the network layer too, the same as an <img> or any other reference - " +
                "it is not enumerated by any tag/attribute allow-list, which is exactly why denying the request at the network layer is the fix");
        }

        private static ISettingsManager CreateSettingsManager(bool allowExternalResources)
        {
            var settingsManagerMock = new Mock<ISettingsManager>();
            settingsManagerMock
                .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.InvoicePdfAllowExternalResources.Name, null, null))
                .ReturnsAsync(new ObjectSettingEntry { Value = allowExternalResources, DefaultValue = false });
            return settingsManagerMock.Object;
        }

        private static string RenderInvoiceHtml()
        {
            var templateText = File.ReadAllText(GetInvoiceTemplatePath());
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
    }
}
