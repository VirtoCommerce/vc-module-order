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

    [Fact]
    public async Task GeneratePdf_WithExternalResourcesAllowed_StillRendersEmbeddedLogoAndDeniesLoopbackBypass()
    {
        // Arrange: a second real PdfTools() instance anywhere in the process crashes or hangs it, and a
        // second real Convert() call - even on the same shared instance - has proven to hang intermittently
        // in CI too, so this is the ONLY real conversion in the whole test assembly. It covers both
        // properties (embedded content still renders; a network-based bypass is still denied) in one
        // document, using AllowExternalResources=true since that is the more permissive, higher-risk path -
        // the AllowExternalResources=false path is covered by the deny-everything proxy's own fast test.
        var converter = new BasicConverter(new PdfTools());
        await using var server = RecordingHttpServer.Start();
        var targetUrl = $"http://127.0.0.1:{server.Port}/evil";
        var html = RenderInvoiceHtml().Replace(
            "</body>",
            $"<meta http-equiv=\"refresh\" content=\"0;url={targetUrl}\"></body>");
        var controller = CreateController(converter, CreateSettingsManager(allowExternalResources: true));

        // Act
        var pdfBytes = await controller.Generate(html);

        // Assert
        var pdfText = Encoding.Latin1.GetString(pdfBytes);
        EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
            "the embedded data: URI logo must render even when AllowExternalResources is on, " +
            "since it never touches the network");
        server.WasHit.Should().BeFalse(
            "a <meta http-equiv=\"refresh\"> redirect must be denied at the network layer too, the same as an <img> or any other reference - " +
            "it is not enumerated by any tag/attribute allow-list, which is exactly why denying the request at the network layer is the fix; " +
            "a loopback target must stay denied even when external resources are allowed");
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
