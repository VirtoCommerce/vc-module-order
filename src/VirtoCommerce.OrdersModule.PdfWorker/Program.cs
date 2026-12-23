using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using DinkToPdf;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.PdfWorker;

internal static class Program
{
    // wkhtmltopdf 0.12.4 builds its default User-Agent from an application name it reads out of already released
    // memory on Linux. The header then carries garbage bytes, and many servers answer 400 Bad Request, so the
    // image is silently missing from the PDF. An explicit value replaces that default.
    private const string UserAgent = "Mozilla/5.0 (compatible; VirtoCommerce-InvoicePdf)";

    private static int Main(string[] args)
    {
        if (args.Length != 1)
        {
            Console.Error.WriteLine("Usage: VirtoCommerce.OrdersModule.PdfWorker <request-file-path>");
            return 1;
        }

        try
        {
            var request = JsonSerializer.Deserialize<PdfConversionRequest>(File.ReadAllText(args[0]));
            var settings = request.Settings;
            var htmlContent = File.ReadAllText(request.HtmlFilePath);

            // The caller always sets Proxy to one of the two local proxies, but this process is the last line of
            // defense against a request that somehow reaches it without one - refuse rather than silently render
            // with direct network access.
            if (string.IsNullOrEmpty(settings.Proxy))
            {
                Console.Error.WriteLine("Refusing to convert: no Proxy was set on the request.");
                return 1;
            }

            var doc = new HtmlToPdfDocument
            {
                GlobalSettings = {
                    PaperSize = Enum.TryParse<PaperKind>(settings.PaperSize, ignoreCase: true, out var paperSize) ? paperSize : PaperKind.A4,
                    ViewportSize = settings.ViewportSize,
                    DPI = settings.DPI,
                },
                Objects = {
                    new ObjectSettings {
                        HtmlContent = htmlContent,
                        WebSettings = {
                            DefaultEncoding = settings.DefaultEncoding,
                            MinimumFontSize = settings.MinimumFontSize,
                            EnableJavascript = false,
                        },
                        LoadSettings = {
                            BlockLocalFileAccess = true,
                            Proxy = settings.Proxy,
                            CustomHeaders = new Dictionary<string, string> { ["User-Agent"] = UserAgent },
                            // Without this the header is sent for the document only, not for its images.
                            RepeatCustomHeaders = true,
                        },
                    }
                }
            };

            var converter = new SynchronizedConverter(new PdfTools());
            var pdfBytes = converter.Convert(doc);

            // wkhtmltopdf can return a 0-byte result (an internal rendering failure it doesn't surface as an
            // exception) and still exit 0 - treat that as a failure instead of writing an empty "invoice".
            if (IsEmptyResult(pdfBytes))
            {
                Console.Error.WriteLine("PDF conversion produced an empty result.");
                return 1;
            }

            File.WriteAllBytes(request.OutputFilePath, pdfBytes);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    internal static bool IsEmptyResult(byte[] pdfBytes) => pdfBytes == null || pdfBytes.Length == 0;
}
