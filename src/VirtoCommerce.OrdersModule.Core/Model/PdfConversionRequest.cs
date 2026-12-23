namespace VirtoCommerce.OrdersModule.Core.Model
{
    public class PdfConversionRequest
    {
        public string HtmlFilePath { get; set; }
        public string OutputFilePath { get; set; }
        public PdfConversionSettings Settings { get; set; }
    }
}
