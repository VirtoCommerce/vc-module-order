using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using Scriban;
using Scriban.Runtime;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    public class InvoicePdfLogoRenderingTests
    {
        [Fact]
        public void GeneratePdf_LoadImagesDisabled_StillRendersTheEmbeddedLogo()
        {
            // Arrange
            var html = RenderInvoiceHtml();
            var converter = new BasicConverter(new PdfTools());

            // Act
            var withImages = Convert(converter, html, loadImages: true);
            var withoutImages = Convert(converter, html, loadImages: false);

            // Assert
            var withImagesText = Encoding.Latin1.GetString(withImages);
            var withoutImagesText = Encoding.Latin1.GetString(withoutImages);
            withImagesText.Should().Contain("/Image", "the rendered PDF must embed the logo as an image object");
            withoutImagesText.Should().Contain("/Image", "the data: URI logo does not require loading images over the network, so LoadImages=false must not remove it");
            Math.Abs(withoutImages.Length - withImages.Length).Should().BeLessThan(100, "disabling LoadImages must not drop the embedded logo's image data");
        }

        private static byte[] Convert(IConverter converter, string htmlContent, bool loadImages)
        {
            var document = new HtmlToPdfDocument
            {
                GlobalSettings = { PaperSize = PaperKind.A4 },
                Objects =
                {
                    new ObjectSettings
                    {
                        HtmlContent = htmlContent,
                        WebSettings = { LoadImages = loadImages },
                        LoadSettings = { BlockLocalFileAccess = true, Proxy = "127.0.0.1:1" },
                    }
                }
            };
            return converter.Convert(document);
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
