using System;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Web.Pdf;

/// <summary>Converts HTML to PDF - see <see cref="ProcessPdfConversionRunner"/> for the real implementation.</summary>
public interface IPdfConversionRunner
{
    /// <exception cref="TimeoutException">The conversion did not finish within <paramref name="timeout"/>.</exception>
    /// <exception cref="InvalidOperationException">The conversion failed.</exception>
    Task<byte[]> ConvertAsync(string htmlContent, PdfConversionSettings settings, TimeSpan timeout);
}
