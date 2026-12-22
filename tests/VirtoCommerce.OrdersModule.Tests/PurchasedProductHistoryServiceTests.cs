using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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

public sealed class PurchasedProductHistoryServiceTests : IDisposable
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
    public async Task GetSummariesAsync_WithoutStoreOrBuyerScope_Throws(string storeId, string customerId, string organizationId)
    {
        // Without a scope the query would read every buyer's orders.
        var service = new PurchasedProductHistoryService(() => Mock.Of<IOrderRepository>(), Mock.Of<IPlatformMemoryCache>(), Mock.Of<ICurrencyService>());
        var request = new PurchasedProductHistoryRequest { StoreId = storeId, CustomerId = customerId, OrganizationId = organizationId };

        var act = () => service.GetSummariesAsync(request);

        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_CustomerScope_ReadsOnlyTheCustomersOrdersInTheStore()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("own-other-org", Customer, "org-2", "p2");
        SeedOrder("other-customer", Colleague, Organization, "p3");
        SeedOrder("other-store", Customer, Organization, "p4", storeId: "store-2");
        SeedOrder("prototype", Customer, Organization, "p5", isPrototype: true);

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        summaries.Select(x => x.ProductId).Should().BeEquivalentTo("p1", "p2");
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_CustomerAndOrganizationScope_ReadsOnlyThatOrganization()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("own-other-org", Customer, "org-2", "p2");

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer, OrganizationId = Organization });

        summaries.Should().ContainSingle().Which.ProductId.Should().Be("p1");
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_OrganizationScope_ReadsEveryMembersOrders()
    {
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", Colleague, Organization, "p2");
        SeedOrder("other-org", "customer-3", "org-2", "p3");

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, OrganizationId = Organization });

        summaries.Select(x => x.ProductId).Should().BeEquivalentTo("p1", "p2");
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_CountsTheOrdersThatWereNotCancelled()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 30), Item("p1", quantity: 2, price: 10m), Item("p2", quantity: 1, price: 5m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 10), Item("p1", quantity: 3, price: 12m));
        _database.SeedOrder(Order("3", Customer, Organization, daysAgo: 5, isCancelled: true), Item("p1", quantity: 7, price: 9m));
        _database.SeedOrder(Order("4", Customer, Organization, daysAgo: 4, status: ModuleConstants.CustomerOrderStatus.Cancelled), Item("p1", quantity: 7, price: 9m));
        _database.SeedOrder(Order("5", Customer, Organization, daysAgo: 3), Item("p1", quantity: 7, price: 9m, isCancelled: true), Item("p1", quantity: 1, price: 9m, isGift: true));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        var summary = summaries.Single(x => x.ProductId == "p1");
        summary.OrdersCount.Should().Be(2);
        summary.Quantity.Should().Be(5);
        summary.FirstOrderDate.Should().Be(OrderDate(30));
        summary.OrderDaysCount.Should().Be(2);
        summary.LastQuantity.Should().Be(3);
        summary.LastLine.OrderNumber.Should().Be("2");
        summary.LastLine.OrderDate.Should().Be(OrderDate(10));
        summary.LastLine.PlacedPrice.Should().Be(12m);
        summary.LastLine.IsCancelled.Should().BeFalse();
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_ProductBoughtOnlyInCancelledOrdersOrLines_IsLeftOut()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 3, isCancelled: true), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 2), Item("p2", quantity: 1, price: 10m, isCancelled: true));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        summaries.Should().BeEmpty();
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_TakesTheStatusesOfAllOrdersWithTheProduct_CancelledOnesIncluded()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 5, status: "Completed"), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 4, status: "completed"), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("3", Customer, Organization, daysAgo: 3, status: ModuleConstants.CustomerOrderStatus.Cancelled), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("4", Customer, Organization, daysAgo: 2, status: "Processing"), Item("p1", quantity: 1, price: 10m, isCancelled: true), Item("p2", quantity: 1, price: 10m));
        _database.SeedOrder(Order("5", Customer, Organization, daysAgo: 1, status: "Shipped"), Item("p1", quantity: 1, price: 10m, isGift: true));
        _database.SeedOrder(Order("6", "another-customer", Organization, status: "Rejected"), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("7", Customer, Organization, status: "Draft", isPrototype: true), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("8", Customer, Organization, status: ""), Item("p1", quantity: 1, price: 10m));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        summaries.Single(x => x.ProductId == "p1").OrderStatuses.Select(x => x.ToUpperInvariant())
            .Should().BeEquivalentTo("COMPLETED", "CANCELLED", "PROCESSING");
        summaries.Single(x => x.ProductId == "p2").OrderStatuses.Should().Equal("Processing");
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_ProductTwiceInTheLastOrder_SumsTheLastQuantity_AndKeepsTheLargerLine()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 3), Item("p1", quantity: 10, price: 10m), Item("p1", quantity: 100, price: 8m));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        var summary = summaries.Should().ContainSingle().Subject;
        summary.OrdersCount.Should().Be(1);
        summary.LastQuantity.Should().Be(110);
        summary.LastLine.Quantity.Should().Be(100);
        summary.LastLine.PlacedPrice.Should().Be(8m);
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_OrdersOnTheSameDay_CountAsOneDay()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 30), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 0, hour: 1), Item("p1", quantity: 1, price: 10m));
        _database.SeedOrder(Order("3", Customer, Organization, daysAgo: 0, hour: 3), Item("p1", quantity: 1, price: 10m));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        var summary = summaries.Should().ContainSingle().Subject;
        summary.OrdersCount.Should().Be(3);
        summary.OrderDaysCount.Should().Be(2);
        summary.LastLine.OrderNumber.Should().Be("3");
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_TwoOrdersAtTheSameTime_TakesTheLastLineFromTheHigherNumber()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 1), Item("p1", quantity: 5, price: 10m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 1), Item("p1", quantity: 2, price: 11m));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        var summary = summaries.Should().ContainSingle().Subject;
        summary.LastLine.OrderNumber.Should().Be("2");
        summary.LastQuantity.Should().Be(2);
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_LastOrderOfAnotherProduct_DoesNotChangeTheLastLine()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 10), Item("p1", quantity: 1, price: 10m), Item("p2", quantity: 1, price: 5m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 1), Item("p2", quantity: 4, price: 6m));

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        summaries.ToDictionary(x => x.ProductId, x => (x.LastLine.OrderNumber, x.LastQuantity)).Should().BeEquivalentTo(new Dictionary<string, (string, int)>
        {
            ["p1"] = ("1", 1),
            ["p2"] = ("2", 4),
        });
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_ProjectsTheLastLine()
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
                Price = 10.004m,
                DiscountAmount = 3.3333m,
                TaxPercentRate = 0.2m,
                Currency = "EUR",
                IsDiscountAmountRounded = true,
            });

        var summaries = await GetSummariesNoCacheAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });

        summaries.Should().ContainSingle().Which.LastLine.Should().BeEquivalentTo(new PurchasedProductLine
        {
            OrderNumber = "o1",
            OrderDate = OrderDate(0),
            OrderStatus = "Completed",
            IsCancelled = false,
            ProductId = "p1",
            Name = "Bolt",
            Sku = "SKU-1",
            ImageUrl = "bolt.png",
            CatalogId = "catalog-1",
            CategoryId = "category-1",
            Quantity = 3,
            Price = 10.004m,
            PriceWithTax = 12m,
            DiscountAmount = 3.3333m,
            TaxPercentRate = 0.2m,
            PlacedPrice = 6.67m,
            PlacedPriceWithTax = 8.004m,
            Currency = "EUR",
            IsDiscountAmountRounded = true,
        }, options => options.Excluding(x => x.OrderId));
    }

    [Fact]
    public async Task GetLinesAsync_ReturnsTheLinesOfTheProducts_CancelledOnesMarked()
    {
        _database.SeedOrder(
            Order("active", Customer, Organization),
            Item("kept", quantity: 1, price: 10m),
            Item("cancelled-line", quantity: 1, price: 10m, isCancelled: true),
            Item("gift", quantity: 1, price: 0m, isGift: true),
            Item("not-requested", quantity: 1, price: 10m));
        _database.SeedOrder(Order("cancelled", Customer, Organization, isCancelled: true), Item("in-cancelled-order", quantity: 1, price: 10m));
        _database.SeedOrder(Order("cancelled-by-status", Customer, Organization, status: ModuleConstants.CustomerOrderStatus.Cancelled), Item("in-order-with-cancelled-status", quantity: 1, price: 10m));
        _database.SeedOrder(Order("colleague", Colleague, Organization), Item("kept", quantity: 1, price: 10m));
        var service = CreateService(Mock.Of<IPlatformMemoryCache>());

        var lines = await service.GetLinesAsync(
            new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer },
            ["kept", "cancelled-line", "gift", "in-cancelled-order", "in-order-with-cancelled-status"]);

        lines.ToDictionary(x => x.ProductId, x => x.IsCancelled).Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            ["kept"] = false,
            ["cancelled-line"] = true,
            ["in-cancelled-order"] = true,
            ["in-order-with-cancelled-status"] = true,
        });
        lines.Should().OnlyContain(x => x.PlacedPrice == 10m);
    }

    [Fact]
    public async Task GetSummariesNoCacheAsync_LastOrderDatesInSeveralBatches_SameAsInOne()
    {
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 30), Item("p1", quantity: 2, price: 10m), Item("p2", quantity: 1, price: 5m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 10), Item("p1", quantity: 3, price: 12m), Item("p3", quantity: 4, price: 7m));
        _database.SeedOrder(Order("3", Customer, Organization, daysAgo: 5), Item("p3", quantity: 1, price: 7m), Item("p4", quantity: 6, price: 2m));
        var request = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer };
        var service = CreateService(Mock.Of<IPlatformMemoryCache>());
        var batchedService = new TestablePurchasedProductHistoryService(_database.CreateRepository, Mock.Of<IPlatformMemoryCache>(), CreateCurrencyService()) { BatchSize = 1 };

        var summaries = await service.LoadAsync(request);
        var batchedSummaries = await batchedService.LoadAsync(request);

        summaries.Should().HaveCount(4);
        batchedSummaries.Should().BeEquivalentTo(summaries);
    }

    [Fact]
    public async Task GetLinesAsync_ProductsInSeveralBatches_ReadsEveryProduct()
    {
        _database.SeedOrder(Order("1", Customer, Organization), Item("p1", quantity: 1, price: 10m), Item("p2", quantity: 1, price: 10m), Item("p3", quantity: 1, price: 10m));
        var service = new TestablePurchasedProductHistoryService(_database.CreateRepository, Mock.Of<IPlatformMemoryCache>(), CreateCurrencyService()) { BatchSize = 2 };

        var lines = await service.GetLinesAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer }, ["p1", "p2", "p3", "p1"]);

        lines.Select(x => x.ProductId).Should().BeEquivalentTo(["p1", "p2", "p3"]);
    }

    [Fact]
    public async Task CancelledOrderRuleOverridden_AppliesToTheSummariesAndTheLines()
    {
        // A project that adds a cancelled status overrides one method, and both reads follow it.
        _database.SeedOrder(Order("1", Customer, Organization, daysAgo: 10), Item("p1", quantity: 2, price: 10m));
        _database.SeedOrder(Order("2", Customer, Organization, daysAgo: 5, status: "Rejected"), Item("p1", quantity: 3, price: 10m));
        var request = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer };
        var service = new TestablePurchasedProductHistoryService(_database.CreateRepository, Mock.Of<IPlatformMemoryCache>(), CreateCurrencyService()) { CancelledStatus = "Rejected" };

        var summary = (await service.LoadAsync(request)).Single();
        var lines = await service.GetLinesAsync(request, ["p1"]);

        summary.OrdersCount.Should().Be(1);
        summary.LastLine.OrderNumber.Should().Be("1");
        lines.ToDictionary(x => x.OrderNumber, x => x.IsCancelled).Should().BeEquivalentTo(new Dictionary<string, bool>
        {
            ["1"] = false,
            ["2"] = true,
        });
    }

    [Fact]
    public async Task GetLinesAsync_NoProducts_ReadsNothing()
    {
        var repositoryFactory = new Mock<Func<IOrderRepository>>();
        var service = new PurchasedProductHistoryService(repositoryFactory.Object, Mock.Of<IPlatformMemoryCache>(), CreateCurrencyService());

        var lines = await service.GetLinesAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer }, []);

        lines.Should().BeEmpty();
        repositoryFactory.Verify(x => x(), Times.Never);
    }

    [Fact]
    public async Task GetSummariesAsync_OrderOfTheCustomerSaved_ReloadsOnlyThatCustomersProducts()
    {
        var service = CreateCachedService();
        var ownRequest = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer };
        var colleagueRequest = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Colleague };
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", Colleague, Organization, "p2");
        await service.GetSummariesAsync(ownRequest);
        await service.GetSummariesAsync(colleagueRequest);
        SeedOrder("own-2", Customer, Organization, "p3");
        SeedOrder("colleague-2", Colleague, Organization, "p4");

        var cached = await service.GetSummariesAsync(ownRequest);
        PurchasedProductHistoryCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Customer });
        var reloaded = await service.GetSummariesAsync(ownRequest);
        var colleagueSummaries = await service.GetSummariesAsync(colleagueRequest);

        cached.Should().ContainSingle();
        reloaded.Should().HaveCount(2);
        colleagueSummaries.Should().ContainSingle();
    }

    [Fact]
    public async Task GetSummariesAsync_OrderOfAnOrganizationMemberSaved_ReloadsTheOrganizationsProducts()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductHistoryRequest { StoreId = Store, OrganizationId = Organization };
        SeedOrder("own", Customer, Organization, "p1");
        await service.GetSummariesAsync(request);
        SeedOrder("colleague", Colleague, Organization, "p2");

        var cached = await service.GetSummariesAsync(request);
        PurchasedProductHistoryCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Colleague, OrganizationId = Organization });
        var reloaded = await service.GetSummariesAsync(request);

        cached.Should().ContainSingle();
        reloaded.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetSummariesAsync_OrderOfTheCustomerSaved_ReloadsTheCustomersProductsWithinTheOrganization()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer, OrganizationId = Organization };
        SeedOrder("own", Customer, Organization, "p1");
        await service.GetSummariesAsync(request);
        SeedOrder("own-2", Customer, Organization, "p2");

        var cached = await service.GetSummariesAsync(request);
        PurchasedProductHistoryCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Colleague, OrganizationId = Organization });
        var afterColleaguesOrder = await service.GetSummariesAsync(request);
        PurchasedProductHistoryCacheRegion.ExpireOwners(new CustomerOrder { CustomerId = Customer, OrganizationId = Organization });
        var reloaded = await service.GetSummariesAsync(request);

        cached.Should().ContainSingle();
        afterColleaguesOrder.Should().ContainSingle();
        reloaded.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetSummariesAsync_ResultChangedByTheCaller_DoesNotChangeTheCache()
    {
        var service = CreateCachedService();
        var request = new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer };
        SeedOrder("own", Customer, Organization, "p1");

        var summaries = await service.GetSummariesAsync(request);
        summaries[0].Quantity = 100;
        summaries[0].LastLine.Quantity = 100;
        summaries[0].OrderStatuses.Clear();
        summaries.Clear();
        var cached = await service.GetSummariesAsync(request);

        var summary = cached.Should().ContainSingle().Subject;
        summary.Quantity.Should().Be(1);
        summary.LastLine.Quantity.Should().Be(1);
        summary.OrderStatuses.Should().Equal("New");
    }

    [Fact]
    public async Task GetSummariesAsync_AnotherScope_IsNotServedFromTheCache()
    {
        var service = CreateCachedService();
        SeedOrder("own", Customer, Organization, "p1");
        SeedOrder("colleague", Colleague, Organization, "p2");

        await service.GetSummariesAsync(new PurchasedProductHistoryRequest { StoreId = Store, CustomerId = Customer });
        var summaries = await service.GetSummariesAsync(new PurchasedProductHistoryRequest { StoreId = Store, OrganizationId = Organization });

        summaries.Should().HaveCount(2);
    }

    private void SeedOrder(string number, string customerId, string organizationId, string productId, string storeId = Store, bool isPrototype = false)
    {
        _database.SeedOrder(
            Order(number, customerId, organizationId, storeId: storeId, isPrototype: isPrototype),
            Item(productId, quantity: 1, price: 10m));
    }

    private static CustomerOrderEntity Order(string number, string customerId, string organizationId,
        string storeId = Store, string status = "New", bool isCancelled = false, bool isPrototype = false, int daysAgo = 0, int hour = 0)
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
            CreatedDate = OrderDate(daysAgo).AddHours(hour),
            ModifiedDate = OrderDate(daysAgo),
        };
    }

    private static LineItemEntity Item(string productId, int quantity, decimal price, bool isCancelled = false, bool isGift = false)
    {
        return new LineItemEntity { ProductId = productId, Quantity = quantity, Price = price, IsCancelled = isCancelled, IsGift = isGift };
    }

    private static DateTime OrderDate(int daysAgo)
    {
        return _orderDate.AddDays(-daysAgo);
    }

    private Task<IList<PurchasedProductSummary>> GetSummariesNoCacheAsync(PurchasedProductHistoryRequest request)
    {
        return CreateService(Mock.Of<IPlatformMemoryCache>()).LoadAsync(request);
    }

    private TestablePurchasedProductHistoryService CreateService(IPlatformMemoryCache cache)
    {
        return new TestablePurchasedProductHistoryService(_database.CreateRepository, cache, CreateCurrencyService());
    }

    private PurchasedProductHistoryService CreateCachedService()
    {
        var cache = new PlatformMemoryCache(
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new CachingOptions { CacheEnabled = true }),
            Mock.Of<ILogger<PlatformMemoryCache>>());

        return CreateService(cache);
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

    private sealed class TestablePurchasedProductHistoryService(Func<IOrderRepository> repositoryFactory, IPlatformMemoryCache platformMemoryCache, ICurrencyService currencyService)
        : PurchasedProductHistoryService(repositoryFactory, platformMemoryCache, currencyService)
    {
        public int? BatchSize { get; init; }

        public string CancelledStatus { get; init; }

        protected override int QueryBatchSize => BatchSize ?? base.QueryBatchSize;

        public Task<IList<PurchasedProductSummary>> LoadAsync(PurchasedProductHistoryRequest request)
        {
            return GetSummariesNoCacheAsync(request);
        }

        protected override Expression<Func<CustomerOrderEntity, bool>> IsCancelledOrder()
        {
            if (CancelledStatus is null)
            {
                return base.IsCancelledOrder();
            }

            var status = CancelledStatus;
            Expression<Func<CustomerOrderEntity, bool>> isCancelled = x => x.IsCancelled || x.Status == ModuleConstants.CustomerOrderStatus.Cancelled || x.Status == status;

            return isCancelled;
        }
    }
}
