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
        // Exact pixel size of the shipped template's embedded logo. Anchored on dimensions rather than a
        // generic "/Image" substring (which also matches unrelated keys like "/ImageMask") so a missing
        // logo fails the test instead of passing by coincidence. wkhtmltopdf may place /Width and /Height
        // on the same line or separate lines depending on stream formatting, hence the regex.
        [GeneratedRegex(@"/Width\s+205\s*\r?\n?\s*/Height\s+42", RegexOptions.Singleline)]
        private static partial Regex EmbeddedLogoImageObjectPattern();

        [Fact]
        public async Task GeneratePdf_RegardlessOfAllowExternalResources_StillRendersEmbeddedLogo()
        {
            // Arrange: goes through the real controller method so this fails if LoadImages is ever re-tied to the
            // setting. Both cases share one converter and run in this fixed order (secure default first) rather
            // than as separate [Theory] cases, because wkhtmltopdf caches the decoded data: image at the process
            // level - as independent xUnit cases, the secure-default case could pass on a cache already warmed by
            // the other case, regardless of which order xUnit happens to run them in.
            var converter = new BasicConverter(new PdfTools());

            // Act / Assert: secure default (external resources blocked)
            await AssertEmbeddedLogoRenders(converter, allowExternalResources: false);

            // Act / Assert: AllowExternalResources enabled
            await AssertEmbeddedLogoRenders(converter, allowExternalResources: true);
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
