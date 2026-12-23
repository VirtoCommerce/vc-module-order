namespace VirtoCommerce.OrdersModule.Core.Model
{
    public class PdfConversionSettings
    {
        public string PaperSize { get; set; }
        public string ViewportSize { get; set; }
        public int? DPI { get; set; }
        public string DefaultEncoding { get; set; }
        public int? MinimumFontSize { get; set; }
        public string Proxy { get; set; }
    }
}
