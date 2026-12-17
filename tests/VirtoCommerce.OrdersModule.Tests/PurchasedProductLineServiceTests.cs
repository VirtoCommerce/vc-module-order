using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.OrdersModule.Tests.Infrastructure;
using VirtoCommerce.Platform.Caching;
using VirtoCommerce.Platform.Core.Caching;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

public sealed class PurchasedProductLineServiceTests : IDisposable
{
    private const string Store = "store-1";
    private const string Customer = "customer-1";
    private const string Organization = "org-1";

    private static readonly DateTime _orderDate = new(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc);

    private readonly SqliteOrderDatabase _database = new();

    public void Dispose()
    {
        _database.Dispose();
    }

    [Theory]
    [InlineData(null, "customer", null)]
    [InlineData("store", null, null)]
    [InlineData("store", "", "")]
    public async Task GetLinesAsync_WithoutStoreOrBuyerScope_Throws(string storeId, string customerId, string organizationId)
    {
        // Without a scope the query would read every buyer's orders.
        var service = new PurchasedProductLineService(() => Mock.Of<IOrderRepository>(), Mock.Of<IPlatformMemoryCache>());
        var request = new PurchasedProductLinesRequest { StoreId = storeId, CustomerId = customerId, OrganizationId = organizationId };

        var act = () => service.GetLinesAsync(request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task LoadLines_CustomerScope_ReadsOnlyTheCustomersOrdersInTheStore()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("own-other-org", Customer, "org-2", "p2");
        SeedOrder("other-customer", "customer-2", Organization, "p3");
        SeedOrder("other-store", Customer, Organization, "p4", storeId: "store-2");
        SeedOrder("prototype", Customer, Organization, "p5", isPrototype: true);

        var lines = await LoadLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });

        lines.Select(x => x.OrderNumber).Should().BeEquivalentTo("own", "own-other-org");
    }

    [Fact]
    public async Task LoadLines_CustomerAndOrganizationScope_ReadsOnlyThatOrganization()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("own-other-org", Customer, "org-2", "p2");

        var lines = await LoadLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer, OrganizationId = Organization });

        lines.Should().ContainSingle().Which.OrderNumber.Should().Be("own");
    }

    [Fact]
    public async Task LoadLines_OrganizationScope_ReadsEveryMembersOrders()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", "customer-2", Organization, "p2");
        SeedOrder("other-org", "customer-3", "org-2", "p3");

        var lines = await LoadLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, OrganizationId = Organization });

        lines.Select(x => x.OrderNumber).Should().BeEquivalentTo("own", "colleague");
    }

    [Fact]
    public async Task LoadLines_ProjectsTheLine()
    {
        _database.SeedOrder(
            Order("o1", Customer, Organization, status: "Completed"),
            new LineItemEntity
            {
                ProductId = "p1",
                Name = "Bolt",
                Sku = "SKU-1",
                ImageUrl = "bolt.png",
                CatalogId = "catalog-1",
                CategoryId = "category-1",
                Quantity = 3,
                Price = 10m,
                DiscountAmount = 1.5m,
                PriceWithTax = 12m,
                DiscountAmountWithTax = 1.8m,
                Currency = "EUR",
                IsDiscountAmountRounded = true,
            });

        var lines = await LoadLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });

        lines.Should().ContainSingle().Which.Should().BeEquivalentTo(new PurchasedProductLine
        {
            OrderNumber = "o1",
            OrderDate = _orderDate,
            Status = "Completed",
            IsCancelled = false,
            ProductId = "p1",
            Name = "Bolt",
            Sku = "SKU-1",
            ImageUrl = "bolt.png",
            CatalogId = "catalog-1",
            CategoryId = "category-1",
            Quantity = 3,
            PlacedPrice = 8.5m,
            PlacedPriceWithTax = 10.2m,
            Currency = "EUR",
            IsDiscountAmountRounded = true,
        }, options => options.Excluding(x => x.OrderId));
    }

    [Fact]
    public async Task LoadLines_MarksCancelledOrdersByFlagOrStatus_AndCancelledLines_AndSkipsGifts()
    {
        _database.SeedOrder(
            Order("active", Customer, Organization),
            new LineItemEntity { ProductId = "kept" },
            new LineItemEntity { ProductId = "cancelled-line", IsCancelled = true },
            new LineItemEntity { ProductId = "gift", IsGift = true });
        _database.SeedOrder(
            Order("cancelled", Customer, Organization, isCancelled: true),
            new LineItemEntity { ProductId = "in-cancelled-order" });
        _database.SeedOrder(
            Order("cancelled-by-status", Customer, Organization, status: ModuleConstants.CustomerOrderStatus.Cancelled),
            new LineItemEntity { ProductId = "in-order-with-cancelled-status" });

        var lines = await LoadLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });

        lines.ToDictionary(x => x.ProductId, x => x.IsCancelled).Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            ["kept"] = false,
            ["cancelled-line"] = true,
            ["in-cancelled-order"] = true,
            ["in-order-with-cancelled-status"] = true,
        });
    }

    [Fact]
    public async Task GetLinesAsync_SameRequest_IsServedFromTheCacheUntilOrdersChange()
    {
        using var ordersChanged = new CancellationTokenSource();
        var service = new CachedPurchasedProductLineService(_database.CreateRepository, () => new CancellationChangeToken(ordersChanged.Token));
        SeedOrder("o1", Customer, Organization, "p1");

        var first = await service.GetLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });
        SeedOrder("o2", Customer, Organization, "p2");
        var cached = await service.GetLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });
        ordersChanged.Cancel();
        var reloaded = await service.GetLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });

        first.Should().ContainSingle();
        cached.Should().ContainSingle();
        reloaded.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetLinesAsync_AnotherScope_IsNotServedFromTheCache()
    {
        using var ordersChanged = new CancellationTokenSource();
        var service = new CachedPurchasedProductLineService(_database.CreateRepository, () => new CancellationChangeToken(ordersChanged.Token));
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", "customer-2", Organization, "p2");

        await service.GetLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer });
        var lines = await service.GetLinesAsync(new PurchasedProductLinesRequest { StoreId = Store, OrganizationId = Organization });

        lines.Should().HaveCount(2);
    }

    private void SeedOrder(string number, string customerId, string organizationId, string productId, string storeId = Store, bool isPrototype = false)
    {
        _database.SeedOrder(
            Order(number, customerId, organizationId, storeId: storeId, isPrototype: isPrototype),
            new LineItemEntity { ProductId = productId, Quantity = 1, Price = 10m });
    }

    private static CustomerOrderEntity Order(string number, string customerId, string organizationId,
        string storeId = Store, string status = "New", bool isCancelled = false, bool isPrototype = false)
    {
        return new CustomerOrderEntity
        {
            Number = number,
            CustomerId = customerId,
            OrganizationId = organizationId,
            StoreId = storeId,
            Status = status,
            IsCancelled = isCancelled,
            IsPrototype = isPrototype,
            CreatedDate = _orderDate,
            ModifiedDate = _orderDate,
        };
    }

    private Task<IList<PurchasedProductLine>> LoadLinesAsync(PurchasedProductLinesRequest request)
    {
        return new TestablePurchasedProductLineService(_database.CreateRepository).LoadAsync(request);
    }

    private sealed class CachedPurchasedProductLineService(Func<IOrderRepository> repositoryFactory, Func<IChangeToken> createChangeToken)
        : PurchasedProductLineService(repositoryFactory, CreateCache())
    {
        protected override IChangeToken CreateChangeToken(PurchasedProductLinesRequest request)
        {
            return createChangeToken();
        }

        private static PlatformMemoryCache CreateCache()
        {
            return new PlatformMemoryCache(
                new MemoryCache(new MemoryCacheOptions()),
                Options.Create(new CachingOptions { CacheEnabled = true }),
                Mock.Of<ILogger<PlatformMemoryCache>>());
        }
    }

    private sealed class TestablePurchasedProductLineService(Func<IOrderRepository> repositoryFactory)
        : PurchasedProductLineService(repositoryFactory, Mock.Of<IPlatformMemoryCache>())
    {
        public Task<IList<PurchasedProductLine>> LoadAsync(PurchasedProductLinesRequest request)
        {
            return LoadLinesAsync(request);
        }
    }
}
