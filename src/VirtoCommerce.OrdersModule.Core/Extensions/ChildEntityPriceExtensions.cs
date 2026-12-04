using System;
using System.Collections.Generic;
using System.Linq;
using VirtoCommerce.OrdersModule.Core.Model;

namespace VirtoCommerce.OrdersModule.Core.Extensions;

/// <summary>
/// Price redaction for child entities that carry money but are not order operations, so they have no
/// ReduceDetails/RestoreDetails of their own: configuration items of a configured line item and the
/// gateway transactions of a payment.
/// </summary>
public static class ChildEntityPriceExtensions
{
    public static void RemovePrices(this IEnumerable<ConfigurationItem> configurationItems)
    {
        foreach (var configurationItem in configurationItems ?? Array.Empty<ConfigurationItem>())
        {
            configurationItem.Price = 0m;
            configurationItem.SalePrice = 0m;
        }
    }

    public static void RestorePrices(this IEnumerable<ConfigurationItem> configurationItems, IEnumerable<ConfigurationItem> originalItems)
    {
        var originalById = GetById(originalItems, x => x.Id);

        foreach (var configurationItem in configurationItems ?? Array.Empty<ConfigurationItem>())
        {
            if (configurationItem.Id != null && originalById.TryGetValue(configurationItem.Id, out var original))
            {
                configurationItem.Price = original.Price;
                configurationItem.SalePrice = original.SalePrice;
            }
        }
    }

    /// <summary>
    /// Raw gateway request and response payloads usually repeat the amount, so they are withheld with it.
    /// </summary>
    public static void RemovePrices(this IEnumerable<PaymentGatewayTransaction> transactions)
    {
        foreach (var transaction in transactions ?? Array.Empty<PaymentGatewayTransaction>())
        {
            transaction.Amount = 0m;
            transaction.RequestData = null;
            transaction.ResponseData = null;
        }
    }

    public static void RestorePrices(this IEnumerable<PaymentGatewayTransaction> transactions, IEnumerable<PaymentGatewayTransaction> originalTransactions)
    {
        var originalById = GetById(originalTransactions, x => x.Id);

        foreach (var transaction in transactions ?? Array.Empty<PaymentGatewayTransaction>())
        {
            if (transaction.Id != null && originalById.TryGetValue(transaction.Id, out var original))
            {
                transaction.Amount = original.Amount;
                transaction.RequestData = original.RequestData;
                transaction.ResponseData = original.ResponseData;
            }
        }
    }

    private static Dictionary<string, T> GetById<T>(IEnumerable<T> items, Func<T, string> getId)
    {
        return (items ?? Array.Empty<T>())
            .Where(x => getId(x) != null)
            .GroupBy(getId)
            .ToDictionary(x => x.Key, x => x.First());
    }
}
