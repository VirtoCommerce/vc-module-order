using System.Linq;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Data.Caching;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Events;

namespace VirtoCommerce.OrdersModule.Data.Handlers;

/// <summary>
/// Expires the purchased product lines of the customer and the organization an order was moved from.
/// The order service expires only the order's current owners.
/// </summary>
public class ExpirePurchasedProductLinesOrderChangedEventHandler : IEventHandler<OrderChangedEvent>
{
    public virtual Task Handle(OrderChangedEvent message)
    {
        var movedOrders = message.ChangedEntries
            .Where(x => x.EntryState == EntryState.Modified && x.OldEntry != null && x.NewEntry != null && IsMoved(x.OldEntry, x.NewEntry))
            .Select(x => x.OldEntry);

        foreach (var order in movedOrders)
        {
            PurchasedProductLineCacheRegion.ExpireOwners(order);
        }

        return Task.CompletedTask;
    }

    protected virtual bool IsMoved(CustomerOrder oldOrder, CustomerOrder newOrder)
    {
        return !oldOrder.CustomerId.EqualsIgnoreCase(newOrder.CustomerId)
            || !oldOrder.OrganizationId.EqualsIgnoreCase(newOrder.OrganizationId);
    }
}
