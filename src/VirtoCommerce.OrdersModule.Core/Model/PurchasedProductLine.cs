using System;

namespace VirtoCommerce.OrdersModule.Core.Model;

public class PurchasedProductLine : ICloneable
{
    public string OrderId { get; set; }
    public string OrderNumber { get; set; }
    public DateTime OrderDate { get; set; }
    public string OrderStatus { get; set; }

    /// <summary>
    /// The order or the line item was cancelled, by its flag or, for the order, by its status.
    /// </summary>
    public bool IsCancelled { get; set; }

    public string ProductId { get; set; }
    public string Name { get; set; }
    public string Sku { get; set; }
    public string ImageUrl { get; set; }
    public string CatalogId { get; set; }
    public string CategoryId { get; set; }
    public int Quantity { get; set; }

    /// <summary>
    /// Unit price before discounts, without tax, at the precision of the price list.
    /// </summary>
    public decimal Price { get; set; }

    /// <summary>
    /// Unit price before discounts, rounded by the currency, with tax, as the order shows it.
    /// </summary>
    public decimal PriceWithTax { get; set; }

    public decimal DiscountAmount { get; set; }
    public decimal TaxPercentRate { get; set; }

    /// <summary>
    /// Unit price paid, after the line item discount, without tax.
    /// </summary>
    public decimal PlacedPrice { get; set; }

    public decimal PlacedPriceWithTax { get; set; }

    /// <summary>
    /// Whether the discount amount per item was rounded according to the currency settings.
    /// If false, the placed price should not be shown to the buyer, as it may be incorrect.
    /// </summary>
    public bool IsDiscountAmountRounded { get; set; }
    public string Currency { get; set; }

    public virtual object Clone()
    {
        return MemberwiseClone();
    }
}
