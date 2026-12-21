using System;
using System.IO;
using System.Text.Json;
using DinkToPdf;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.PdfWorker;

internal static class Program
{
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
                        },
                    }
                }
            };

            var converter = new SynchronizedConverter(new PdfTools());
            var pdfBytes = converter.Convert(doc);
            File.WriteAllBytes(request.OutputFilePath, pdfBytes);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }
}
