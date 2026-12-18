using System.Collections.Generic;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Core.Services;

public interface IPurchasedProductHistoryService
{
    /// <summary>
    /// Returns one summary per product bought in the request's scope. A product bought only in cancelled orders or line items is left out.
    /// </summary>
    Task<IList<PurchasedProductSummary>> GetSummariesAsync(PurchasedProductHistoryRequest request);

    /// <summary>
    /// Returns the line items with these products in the request's scope, cancelled ones included, in no particular order.
    /// </summary>
    Task<IList<PurchasedProductLine>> GetLinesAsync(PurchasedProductHistoryRequest request, IList<string> productIds);
}
