namespace VirtoCommerce.OrdersModule.Core.Model
{
    public class HtmlToPdfOptions
    {
        public string ViewportSize { get; set; } = "1920x1080";
        public int? DPI { get; set; } = 300;
        public string DefaultEncoding { get; set; } = "utf-8";
        public int? MinimumFontSize { get; set; } = 10;
        public string PaperSize { get; set; } = "A4";
        //use for wkhtmltox's process
        public string Arguments { get; set; } = "--dpi 300 --print-media-type --page-size A4 --encoding \"utf - 8\" --viewport-size \"1920x1080\" ";
        public bool BlockLocalFileAccess { get; set; } = true;
        public bool LoadImages { get; set; } = false;
        public bool EnableJavascript { get; set; } = false;
        //routes all outbound requests through an address nothing listens on, so they fail instead of reaching the network
        public string Proxy { get; set; } = "127.0.0.1:1";
    }
}
