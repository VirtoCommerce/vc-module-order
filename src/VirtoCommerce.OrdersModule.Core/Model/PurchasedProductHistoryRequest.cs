using VirtoCommerce.Platform.Core.Common;

namespace VirtoCommerce.OrdersModule.Core.Model;

/// <summary>
/// One store, and the customer's own orders, an organization's orders, or the customer's orders within an organization.
/// </summary>
public class PurchasedProductHistoryRequest : ValueObject
{
    public string StoreId { get; set; }
    public string CustomerId { get; set; }
    public string OrganizationId { get; set; }
}
