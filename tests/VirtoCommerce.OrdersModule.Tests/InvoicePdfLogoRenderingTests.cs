using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FluentAssertions;
using Scriban;
using Scriban.Runtime;
using VirtoCommerce.OrdersModule.Web.Pdf;
using Xunit;
using static VirtoCommerce.OrdersModule.Tests.InvoicePdfTestSupport;

namespace VirtoCommerce.OrdersModule.Tests;

// See InvoicePdfGenerationTests for why this class joins the same collection.
[Collection("InvoicePdfPipeline")]
public partial class InvoicePdfLogoRenderingTests
{
    [GeneratedRegex(@"/Width\s+205\s*\r?\n?\s*/Height\s+42", RegexOptions.Singleline)]
    private static partial Regex EmbeddedLogoImageObjectPattern();

    private const int SecretImageWidth = 137;
    private const int SecretImageHeight = 59;

    // Real out-of-process worker (not mocked) so these tests exercise the renderer's own network/file blocking end-to-end.
    private static readonly IPdfConversionRunner _realRunner = new ProcessPdfConversionRunner();

    private static bool ContainsImageObjectWithDimensions(string pdfText, int width, int height) =>
        Regex.IsMatch(pdfText, $@"/Width\s+{width}\s*\r?\n?\s*/Height\s+{height}", RegexOptions.Singleline);

    [Fact]
    public async Task GeneratePdf_WithExternalResourcesAllowed_StillRendersEmbeddedLogoDeniesLoopbackImageAndLocalFile()
    {
        // Arrange
        await using var server = RecordingHttpServer.Start();
        var secretFilePath = Path.GetTempFileName();
        await File.WriteAllBytesAsync(secretFilePath, SecretImagePngBytes, TestContext.Current.CancellationToken);
        try
        {
            var secretFileUri = new Uri(secretFilePath).AbsoluteUri;
            var loopbackImageTag = $"<img src=\"http://127.0.0.1:{server.Port}/evil\">";
            var secretFileImageTag = $"<img src=\"{secretFileUri}\">";
            var html = RenderInvoiceHtml().Replace("</body>", loopbackImageTag + secretFileImageTag + "</body>");
            html.Should().Contain(loopbackImageTag).And.Contain(secretFileImageTag,
                "both injected <img> tags must actually be present in the rendered HTML, or the negative " +
                "assertions below would pass vacuously if the template's </body> ever changed (case, whitespace)");
            var controller = CreateController(_realRunner, CreateSettingsManager(storedValue: true, defaultValue: false));

            // Act
            var pdfBytes = await controller.GeneratePdf(html, TestContext.Current.CancellationToken);

            // Assert
            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
                "the embedded data: URI logo must render even when AllowExternalResources is on, " +
                "since it never touches the network");
            server.WasHit.Should().BeFalse(
                "a loopback target must stay denied by the real wkhtmltopdf renderer's own network layer even when " +
                "AllowExternalResources is on, proving LoadSettings.Proxy is actually honored end to end and not just set");
            ContainsImageObjectWithDimensions(pdfText, SecretImageWidth, SecretImageHeight).Should().BeFalse(
                "a local file's image must stay unreachable through the real renderer's own BlockLocalFileAccess " +
                "setting, regardless of AllowExternalResources - checked by its distinctive dimensions, since the PDF's " +
                "compressed content streams and glyph-indexed text can hide a plain-text sentinel even when the file " +
                "really was read");
        }
        finally
        {
            File.Delete(secretFilePath);
        }
    }

    [Fact]
    public async Task GeneratePdf_WithExternalResourcesDeniedByDefault_StillRendersEmbeddedLogoDeniesLoopbackImageAndLocalFile()
    {
        // Arrange: mirrors the allowed-resources test above, through the deny-everything proxy instead.
        await using var server = RecordingHttpServer.Start();
        var secretFilePath = Path.GetTempFileName();
        await File.WriteAllBytesAsync(secretFilePath, SecretImagePngBytes, TestContext.Current.CancellationToken);
        try
        {
            var secretFileUri = new Uri(secretFilePath).AbsoluteUri;
            var loopbackImageTag = $"<img src=\"http://127.0.0.1:{server.Port}/evil\">";
            var secretFileImageTag = $"<img src=\"{secretFileUri}\">";
            var html = RenderInvoiceHtml().Replace("</body>", loopbackImageTag + secretFileImageTag + "</body>");
            html.Should().Contain(loopbackImageTag).And.Contain(secretFileImageTag,
                "both injected <img> tags must actually be present in the rendered HTML, or the negative " +
                "assertions below would pass vacuously if the template's </body> ever changed (case, whitespace)");
            var controller = CreateController(_realRunner, CreateSettingsManager(storedValue: false, defaultValue: false));

            // Act
            var pdfBytes = await controller.GeneratePdf(html, TestContext.Current.CancellationToken);

            // Assert
            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
                "the embedded data: URI logo must render under the secure default too - a positive control: " +
                "if the renderer hadn't actually run, the negative assertions below would pass vacuously");
            server.WasHit.Should().BeFalse(
                "the deny-everything proxy backing the secure default must refuse the outbound request before " +
                "the renderer ever reaches the loopback target, regardless of what was asked for");
            ContainsImageObjectWithDimensions(pdfText, SecretImageWidth, SecretImageHeight).Should().BeFalse(
                "a local file's image must stay unreachable through BlockLocalFileAccess by default too, " +
                "checked by its distinctive dimensions for the same reason as the allowed-resources test above");
        }
        finally
        {
            File.Delete(secretFilePath);
        }
    }

    [Fact]
    public async Task GeneratePdf_WhenTemplateContainsScript_DoesNotExecuteJavascript()
    {
        // Arrange
        var scriptInjectedImageTag = $"<script>document.write('<img src=\"data:image/png;base64,{Convert.ToBase64String(SecretImagePngBytes)}\">');</script>";
        var html = RenderInvoiceHtml().Replace("</body>", scriptInjectedImageTag + "</body>");
        html.Should().Contain(scriptInjectedImageTag,
            "the injected <script> tag must actually be present in the rendered HTML, or the assertion below " +
            "would pass vacuously if the template's </body> ever changed (case, whitespace)");
        var controller = CreateController(_realRunner, CreateSettingsManager(storedValue: false, defaultValue: false));

        // Act
        var pdfBytes = await controller.GeneratePdf(html, TestContext.Current.CancellationToken);

        // Assert
        var pdfText = Encoding.Latin1.GetString(pdfBytes);
        EmbeddedLogoImageObjectPattern().IsMatch(pdfText).Should().BeTrue(
            "the embedded data: URI logo must still render, proving the renderer actually processed this " +
            "document rather than failing silently");
        ContainsImageObjectWithDimensions(pdfText, SecretImageWidth, SecretImageHeight).Should().BeFalse(
            "the script-injected image must never appear, since EnableJavascript=false must stop the <script> " +
            "from ever running - checked by its distinctive dimensions for the same reason as the file-access " +
            "tests above");
    }

    [Fact]
    public async Task GeneratePdf_WithExternalResourcesDeniedByDefault_SendsTheUnresolvedHostNameToTheProxy()
    {
        // Arrange: every other test here uses an IP literal, which the real renderer could in principle have
        // resolved itself before ever reaching the proxy - that would still pass the rest of this suite. A
        // ".invalid" host (RFC 2606) can never resolve, so if it reaches the log at all, the renderer handed it
        // to the proxy unresolved, as a SOCKS5 domain name - the round's central claim.
        const string ProbeHost = "ssrf-probe.invalid";
        var logSpy = new LogSpy();
        LocalDenyProxy.Initialize(logSpy);
        var httpImageTag = $"<img src=\"http://{ProbeHost}/evil.png\">";
        var httpsImageTag = $"<img src=\"https://{ProbeHost}/evil.png\">";
        var html = RenderInvoiceHtml().Replace("</body>", httpImageTag + httpsImageTag + "</body>");
        var controller = CreateController(_realRunner, CreateSettingsManager(storedValue: false, defaultValue: false));

        // Act
        await controller.GeneratePdf(html, TestContext.Current.CancellationToken);

        // Assert
        logSpy.Messages.Should().Contain(message => message.Contains($"{ProbeHost}:80"),
            "the plain-http reference must reach the deny proxy as a SOCKS5 domain name on port 80 - a name the " +
            "renderer could not have resolved itself");
        logSpy.Messages.Should().Contain(message => message.Contains($"{ProbeHost}:443"),
            "the https reference must reach the deny proxy as a SOCKS5 domain name on port 443 too");
    }

    [Fact]
    public async Task GeneratePdf_WithTicketsExactPayload_NeitherLeaksLocalFileNorReachesMetadataService()
    {
        // Arrange: the exact payload VCST-7114 itself names - InvoicePdfGenerationTests exercises this same
        // string, but only ever against a mocked runner; this is the one place it goes through the real,
        // out-of-process renderer end to end.
        const string TicketPayload =
            "<!DOCTYPE html><html><body>" +
            "<iframe src=\"file:///etc/passwd\"></iframe>" +
            "<img src=\"http://169.254.169.254/latest/meta-data/\" />" +
            "</body></html>";
        var logSpy = new LogSpy();
        LocalFilteringProxy.Initialize(logSpy);
        // AllowExternalResources on - the strictest case, since only the address denylist (not merely
        // "external resources off") can still be relied on to stop the metadata probe here.
        var controller = CreateController(_realRunner, CreateSettingsManager(storedValue: true, defaultValue: false));

        // Act
        var pdfBytes = await controller.GeneratePdf(TicketPayload, TestContext.Current.CancellationToken);

        // Assert
        pdfBytes.Should().NotBeEmpty(
            "the renderer must actually process this exact document, not fail silently - the negative " +
            "assertions below would pass vacuously if it never ran");
        logSpy.Messages.Should().Contain(message => message.Contains("169.254.169.254"),
            "the cloud metadata probe must reach the filtering proxy's own address denylist, not be resolved " +
            "or connected to directly by wkhtmltopdf itself");

        if (OperatingSystem.IsLinux())
        {
            // Only meaningful where /etc/passwd actually exists - its real content (not a placeholder sentinel
            // file) is the strongest proof BlockLocalFileAccess stops this exact file:// reference, not just a
            // substitute one crafted to be easy to detect.
            var passwdFirstLine = (await File.ReadAllLinesAsync("/etc/passwd", TestContext.Current.CancellationToken))[0];
            var pdfText = Encoding.Latin1.GetString(pdfBytes);
            pdfText.Should().NotContain(passwdFirstLine,
                "the real /etc/passwd's own content must never reach the rendered PDF");
        }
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
