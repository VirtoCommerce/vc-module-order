using System;
using Microsoft.Extensions.Primitives;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.Platform.Core.Caching;

namespace VirtoCommerce.OrdersModule.Data.Caching;

public class PurchasedProductHistoryCacheRegion : CancellableCacheRegion<PurchasedProductHistoryCacheRegion>
{
    public static IChangeToken CreateChangeToken(PurchasedProductHistoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return !string.IsNullOrEmpty(request.CustomerId)
            ? CreateChangeTokenForKey(GetCustomerKey(request.CustomerId))
            : CreateChangeTokenForKey(GetOrganizationKey(request.OrganizationId));
    }

    public static void ExpireOwners(CustomerOrder order)
    {
        ArgumentNullException.ThrowIfNull(order);

        if (!string.IsNullOrEmpty(order.CustomerId))
        {
            ExpireTokenForKey(GetCustomerKey(order.CustomerId));
        }

        if (!string.IsNullOrEmpty(order.OrganizationId))
        {
            ExpireTokenForKey(GetOrganizationKey(order.OrganizationId));
        }
    }

    private static string GetCustomerKey(string customerId)
    {
        return $"customer:{customerId}";
    }

    private static string GetOrganizationKey(string organizationId)
    {
        return $"organization:{organizationId}";
    }
}
