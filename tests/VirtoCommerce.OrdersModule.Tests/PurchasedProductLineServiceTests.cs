using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.CoreModule.Core.Currency;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Data.Caching;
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
    private const string Colleague = "customer-2";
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
        var service = new PurchasedProductLineService(() => Mock.Of<IOrderRepository>(), Mock.Of<IPlatformMemoryCache>(), Mock.Of<ICurrencyService>());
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
                DiscountAmount = 3.3333m,
                TaxPercentRate = 0.2m,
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
            Price = 10m,
            DiscountAmount = 3.3333m,
            TaxPercentRate = 0.2m,
            PlacedPrice = 6.67m,
            PlacedPriceWithTax = 8.004m,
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
    public async Task GetLinesAsync_OrderOfTheCustomerSaved_ReloadsOnlyThatCustomersLines()
    {
        var service = CreateCachedService();
        var ownRequest = new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer };
        var colleagueRequest = new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Colleague };
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", Colleague, Organization, "p2");
        await service.GetLinesAsync(ownRequest);
        await service.GetLinesAsync(colleagueRequest);
        SeedOrder("own-2", Customer, Organization, "p3");
        SeedOrder("colleague-2", Colleague, Organization, "p4");

        var cached = await service.GetLinesAsync(ownRequest);
        PurchasedProductLineCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Customer });
        var reloaded = await service.GetLinesAsync(ownRequest);
        var colleagueLines = await service.GetLinesAsync(colleagueRequest);

        cached.Should().ContainSingle();
        reloaded.Should().HaveCount(2);
        colleagueLines.Should().ContainSingle();
    }

    [Fact]
    public async Task GetLinesAsync_OrderOfAnOrganizationMemberSaved_ReloadsTheOrganizationsLines()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductLinesRequest { StoreId = Store, OrganizationId = Organization };
        SeedOrder("own", Customer, Organization, "p1");
        await service.GetLinesAsync(request);
        SeedOrder("colleague", Colleague, Organization, "p2");

        PurchasedProductLineCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Colleague, OrganizationId = Organization });
        var lines = await service.GetLinesAsync(request);

        lines.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetLinesAsync_OrderOfTheCustomerSaved_ReloadsTheCustomersLinesWithinTheOrganization()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer, OrganizationId = Organization };
        SeedOrder("own", Customer, Organization, "p1");
        await service.GetLinesAsync(request);
        SeedOrder("own-2", Customer, Organization, "p2");

        PurchasedProductLineCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Customer, OrganizationId = Organization });
        var lines = await service.GetLinesAsync(request);

        lines.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetLinesAsync_ResultChangedByTheCaller_DoesNotChangeTheCache()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductLinesRequest { StoreId = Store, CustomerId = Customer };
        SeedOrder("own", Customer, Organization, "p1");

        var lines = await service.GetLinesAsync(request);
        lines[0].Quantity = 100;
        lines.Clear();
        var cached = await service.GetLinesAsync(request);

        cached.Should().ContainSingle().Which.Quantity.Should().Be(1);
    }

    [Fact]
    public async Task GetLinesAsync_AnotherScope_IsNotServedFromTheCache()
    {
        var service = CreateCachedService();
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", Colleague, Organization, "p2");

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
        return new TestablePurchasedProductLineService(_database.CreateRepository, CreateCurrencyService()).LoadAsync(request);
    }

    private PurchasedProductLineService CreateCachedService()
    {
        var cache = new PlatformMemoryCache(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new CachingOptions { CacheEnabled = true }),
            Mock.Of<ILogger<PlatformMemoryCache>>());

        return new PurchasedProductLineService(_database.CreateRepository, cache, CreateCurrencyService());
    }

    private static ICurrencyService CreateCurrencyService()
    {
        var currencies = new[] { "USD", "EUR" }
            .Select(code => new Currency(new Language("en-US"), code) { RoundingPolicy = new DefaultMoneyRoundingPolicy() })
            .ToList();

        var currencyService = new Mock<ICurrencyService>();
        currencyService.Setup(x => x.GetAllCurrenciesAsync()).ReturnsAsync(currencies);

        return currencyService.Object;
    }

    private sealed class TestablePurchasedProductLineService(Func<IOrderRepository> repositoryFactory, ICurrencyService currencyService)
        : PurchasedProductLineService(repositoryFactory, Mock.Of<IPlatformMemoryCache>(), currencyService)
    {
        public Task<IList<PurchasedProductLine>> LoadAsync(PurchasedProductLinesRequest request)
        {
            return LoadLinesAsync(request);
        }
    }
}
