using System.Collections.Generic;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Core.Services;

public interface IPurchasedProductLineService
{
    /// <summary>
    /// Returns the product line items of every order in the request's scope, cancelled ones included.
    /// </summary>
    Task<IList<PurchasedProductLine>> GetLinesAsync(PurchasedProductLinesRequest request);
}
