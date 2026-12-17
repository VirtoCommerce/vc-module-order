using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Primitives;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Data.Caching;
using VirtoCommerce.OrdersModule.Data.Handlers;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Events;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public class ExpirePurchasedProductLinesOrderChangedEventHandlerTests
{
    private readonly ExpirePurchasedProductLinesOrderChangedEventHandler _handler = new();

    [Fact]
    public async Task Handle_OrderMovedToAnotherCustomer_ExpiresThePreviousOwners()
    {
        var oldOrder = new CustomerOrder { CustomerId = NewId(), OrganizationId = NewId() };
        var newOrder = new CustomerOrder { CustomerId = NewId(), OrganizationId = oldOrder.OrganizationId };
        var oldCustomerToken = CreateCustomerToken(oldOrder.CustomerId);

        await _handler.Handle(new OrderChangedEvent([new GenericChangedEntry<CustomerOrder>(newOrder, oldOrder, EntryState.Modified)]));

        Assert.True(oldCustomerToken.HasChanged);
    }

    [Fact]
    public async Task Handle_OrderKeepsItsOwners_ExpiresNothing()
    {
        var oldOrder = new CustomerOrder { CustomerId = NewId(), OrganizationId = NewId() };
        var newOrder = new CustomerOrder { CustomerId = oldOrder.CustomerId, OrganizationId = oldOrder.OrganizationId, Status = "Completed" };
        var customerToken = CreateCustomerToken(oldOrder.CustomerId);

        await _handler.Handle(new OrderChangedEvent([new GenericChangedEntry<CustomerOrder>(newOrder, oldOrder, EntryState.Modified)]));

        Assert.False(customerToken.HasChanged);
    }

    private static IChangeToken CreateCustomerToken(string customerId)
    {
        return PurchasedProductLineCacheRegion.CreateChangeToken(new PurchasedProductLinesRequest { CustomerId = customerId });
    }

    private static string NewId()
    {
        return Guid.NewGuid().ToString();
    }
}
