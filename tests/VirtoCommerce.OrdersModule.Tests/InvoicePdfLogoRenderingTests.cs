using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using DinkToPdf;
using FluentAssertions;
using Moq;
using Scriban;
using Scriban.Runtime;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

public partial class InvoicePdfLogoRenderingTests
{
    [GeneratedRegex(@"/Width\s+205\s*\r?\n?\s*/Height\s+42", RegexOptions.Singleline)]
    private static partial Regex EmbeddedLogoImageObjectPattern();

    // Known gap: the default (AllowExternalResources=false, LocalDenyProxy) and the positive "a public
    // address is actually allowed through" paths are proven only via LocalDenyProxyTests/LocalFilteringProxyTests
    // at the proxy level, not through this real renderer - a second real Convert() call (even on a new
    // PdfTools() instance) has proven to hang/crash intermittently in CI, and this is the only one in the suite.
    [Fact]
    public async Task GeneratePdf_WithExternalResourcesAllowed_StillRendersEmbeddedLogoDeniesLoopbackImageAndLocalFile()
    {
        // Arrange: the only real Convert() call in the suite - a second one (even on a new PdfTools()
        // instance) has proven to hang/crash intermittently in CI; do not add another.
        var converter = new BasicConverter(new PdfTools());
        await using var server = RecordingHttpServer.Start();
        var secretFilePath = Path.GetTempFileName();
        const string secretFileContent = "VCST-7114-local-file-must-not-leak-into-pdf";
        await File.WriteAllTextAsync(secretFilePath, secretFileContent, TestContext.Current.CancellationToken);
        try
        {
            var secretFileUri = new System.Uri(secretFilePath).AbsoluteUri;
            var html = RenderInvoiceHtml().Replace(
                "</body>",
                $"<img src=\"http://127.0.0.1:{server.Port}/evil\">" +
                $"<iframe src=\"{secretFileUri}\"></iframe></body>");
            var controller = CreateController(converter, CreateSettingsManager(allowExternalResources: true));

            // Act
            var pdfBytes = await controller.Generate(html);

            // Assert
            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
                "the embedded data: URI logo must render even when AllowExternalResources is on, " +
                "since it never touches the network");
            server.WasHit.Should().BeFalse(
                "a loopback target must stay denied by the real wkhtmltopdf renderer's own network layer even when " +
                "AllowExternalResources is on, proving LoadSettings.Proxy is actually honored end to end and not just set");
            pdfText.Should().NotContain(secretFileContent,
                "a local file must stay unreachable through the real renderer's own BlockLocalFileAccess setting, " +
                "regardless of AllowExternalResources");
        }
        finally
        {
            File.Delete(secretFilePath);
        }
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
