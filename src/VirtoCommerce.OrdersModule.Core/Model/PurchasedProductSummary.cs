using System;
using System.Collections.Generic;
using System.Linq;
using VirtoCommerce.Platform.Core.Common;

namespace VirtoCommerce.OrdersModule.Core.Model;

/// <summary>
/// A product bought in the request's scope, counted over the orders and line items that were not cancelled.
/// </summary>
public class PurchasedProductSummary : ICloneable
{
    public string ProductId { get; set; }
    public int OrdersCount { get; set; }
    public int Quantity { get; set; }
    public DateTime FirstOrderDate { get; set; }

    /// <summary>
    /// Number of different calendar days (UTC) the product was ordered on.
    /// </summary>
    public int OrderDaysCount { get; set; }

    /// <summary>
    /// Units in the last order with the product.
    /// </summary>
    public int LastQuantity { get; set; }

    /// <summary>
    /// The line item of the last order with the product; the largest one when that order has several.
    /// </summary>
    public PurchasedProductLine LastLine { get; set; }

    /// <summary>
    /// Statuses of all orders with the product, cancelled ones included.
    /// </summary>
    public IList<string> OrderStatuses { get; set; } = [];

    public virtual object Clone()
    {
        var result = (PurchasedProductSummary)MemberwiseClone();

        result.LastLine = LastLine?.CloneTyped();
        result.OrderStatuses = OrderStatuses?.ToList();

        return result;
    }
}
