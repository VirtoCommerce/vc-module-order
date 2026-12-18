using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using VirtoCommerce.CoreModule.Core.Currency;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Caching;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.Common;
using static VirtoCommerce.OrdersModule.Core.ModuleConstants;

namespace VirtoCommerce.OrdersModule.Data.Services;

public class PurchasedProductHistoryService : IPurchasedProductHistoryService
{
    private readonly Func<IOrderRepository> _repositoryFactory;
    private readonly IPlatformMemoryCache _platformMemoryCache;
    private readonly ICurrencyService _currencyService;

    public PurchasedProductHistoryService(Func<IOrderRepository> repositoryFactory, IPlatformMemoryCache platformMemoryCache, ICurrencyService currencyService)
    {
        _repositoryFactory = repositoryFactory;
        _platformMemoryCache = platformMemoryCache;
        _currencyService = currencyService;
    }

    public virtual async Task<IList<PurchasedProductSummary>> GetSummariesAsync(PurchasedProductHistoryRequest request)
    {
        EnsureScope(request);

        var cacheKey = CacheKey.With(GetType(), nameof(GetSummariesAsync), request.GetCacheKey());

        var summaries = await _platformMemoryCache.GetOrCreateExclusiveAsync(cacheKey, async options =>
        {
            // Attached before the load, so an order saved while it runs expires the entry instead of being missed.
            options.AddExpirationToken(CreateCacheToken(request));

            return await GetSummariesNoCacheAsync(request);
        });

        return summaries.Select(x => x.CloneTyped()).ToList();
    }

    public virtual async Task<IList<PurchasedProductLine>> GetLinesAsync(PurchasedProductHistoryRequest request, IList<string> productIds)
    {
        EnsureScope(request);

        if (productIds.IsNullOrEmpty())
        {
            return [];
        }

        using var repository = _repositoryFactory();

        var lines = await SelectLines(BuildOrderQuery(repository, request), BuildLineItemQuery(repository).Where(x => productIds.Contains(x.ProductId))).ToListAsync();

        await CalculatePricesAsync(lines);

        return lines;
    }

    protected virtual void EnsureScope(PurchasedProductHistoryRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrEmpty(request.StoreId))
        {
            throw new ArgumentException("StoreId is required.", nameof(request));
        }

        if (string.IsNullOrEmpty(request.CustomerId) && string.IsNullOrEmpty(request.OrganizationId))
        {
            throw new ArgumentException("CustomerId or OrganizationId is required: purchased products are read for one buyer's scope.", nameof(request));
        }
    }

    protected virtual IChangeToken CreateCacheToken(PurchasedProductHistoryRequest request)
    {
        // Expired by the order service on every save or delete of an order of this customer or organization.
        return PurchasedProductHistoryCacheRegion.CreateChangeToken(request);
    }

    protected virtual async Task<IList<PurchasedProductSummary>> GetSummariesNoCacheAsync(PurchasedProductHistoryRequest request)
    {
        using var repository = _repositoryFactory();

        var orders = WhereNotCancelled(BuildOrderQuery(repository, request));
        var items = WhereNotCancelled(BuildLineItemQuery(repository));

        // Grouped by order, then by day, then by product, instead of counting distinct orders and days:
        // with two distinct counts, SQL Server aggregates the lines once for each of them.
        var totals = await orders
            .Join(items, order => order.Id, item => item.CustomerOrderId, (order, item) => new { item.ProductId, item.CustomerOrderId, item.Quantity, order.CreatedDate })
            .GroupBy(x => new { x.ProductId, x.CustomerOrderId, x.CreatedDate })
            .Select(group => new { group.Key.ProductId, group.Key.CreatedDate, Quantity = group.Sum(x => x.Quantity) })
            .GroupBy(x => new { x.ProductId, x.CreatedDate.Date })
            .Select(group => new
            {
                group.Key.ProductId,
                OrdersCount = group.Count(),
                Quantity = group.Sum(x => x.Quantity),
                FirstOrderDate = group.Min(x => x.CreatedDate),
                LastOrderDate = group.Max(x => x.CreatedDate),
            })
            .GroupBy(x => x.ProductId)
            .Select(group => new
            {
                ProductId = group.Key,
                OrdersCount = group.Sum(x => x.OrdersCount),
                Quantity = group.Sum(x => x.Quantity),
                FirstOrderDate = group.Min(x => x.FirstOrderDate),
                LastOrderDate = group.Max(x => x.LastOrderDate),
                OrderDaysCount = group.Count(),
            })
            .ToListAsync();

        if (totals.Count == 0)
        {
            return [];
        }

        // Nullable: the platform maps dates through a DateTime? converter, and PostgreSQL fails to translate a list of non-nullable ones.
        var lastOrderDates = totals.Select(x => (DateTime?)x.LastOrderDate).Distinct().ToList();
        var lastOrderLines = await SelectLines(orders.Where(x => lastOrderDates.Contains(x.CreatedDate)), items).ToListAsync();

        await CalculatePricesAsync(lastOrderLines);

        var linesByProduct = lastOrderLines.ToLookup(x => x.ProductId, StringComparer.OrdinalIgnoreCase);
        var summaries = new List<PurchasedProductSummary>();

        foreach (var total in totals)
        {
            var lines = linesByProduct[total.ProductId].Where(x => x.OrderDate == total.LastOrderDate).ToList();

            // The last order was cancelled or deleted between the two reads.
            if (lines.Count == 0)
            {
                continue;
            }

            var lastLine = lines
                .OrderByDescending(x => x.OrderNumber)
                .ThenByDescending(x => x.Quantity)
                .First();

            var summary = AbstractTypeFactory<PurchasedProductSummary>.TryCreateInstance();
            summary.ProductId = total.ProductId;
            summary.OrdersCount = total.OrdersCount;
            summary.Quantity = total.Quantity;
            summary.FirstOrderDate = total.FirstOrderDate;
            summary.OrderDaysCount = total.OrderDaysCount;
            summary.LastQuantity = lines.Where(x => x.OrderId == lastLine.OrderId).Sum(x => x.Quantity);
            summary.LastLine = lastLine;

            summaries.Add(summary);
        }

        return summaries;
    }

    protected virtual IQueryable<CustomerOrderEntity> BuildOrderQuery(IOrderRepository repository, PurchasedProductHistoryRequest request)
    {
        var query = repository.CustomerOrders.Where(x => !x.IsPrototype && x.StoreId == request.StoreId);

        if (!string.IsNullOrEmpty(request.CustomerId))
        {
            query = query.Where(x => x.CustomerId == request.CustomerId);
        }

        if (!string.IsNullOrEmpty(request.OrganizationId))
        {
            query = query.Where(x => x.OrganizationId == request.OrganizationId);
        }

        return query;
    }

    protected virtual IQueryable<LineItemEntity> BuildLineItemQuery(IOrderRepository repository)
    {
        return repository.LineItems.Where(x => !x.IsGift);
    }

    protected virtual IQueryable<CustomerOrderEntity> WhereNotCancelled(IQueryable<CustomerOrderEntity> orders)
    {
        return orders.Where(x => !x.IsCancelled && x.Status != CustomerOrderStatus.Cancelled);
    }

    protected virtual IQueryable<LineItemEntity> WhereNotCancelled(IQueryable<LineItemEntity> items)
    {
        return items.Where(x => !x.IsCancelled);
    }

    protected virtual IQueryable<PurchasedProductLine> SelectLines(IQueryable<CustomerOrderEntity> orders, IQueryable<LineItemEntity> items)
    {
        return orders.Join(
            items,
            order => order.Id,
            item => item.CustomerOrderId,
            (order, item) => new PurchasedProductLine
            {
                OrderId = order.Id,
                OrderNumber = order.Number,
                OrderDate = order.CreatedDate,
                OrderStatus = order.Status,
                IsCancelled = order.IsCancelled || order.Status == CustomerOrderStatus.Cancelled || item.IsCancelled,
                ProductId = item.ProductId,
                Name = item.Name,
                Sku = item.Sku,
                ImageUrl = item.ImageUrl,
                CatalogId = item.CatalogId,
                CategoryId = item.CategoryId,
                Quantity = item.Quantity,
                Price = item.Price,
                DiscountAmount = item.DiscountAmount,
                TaxPercentRate = item.TaxPercentRate,
                IsDiscountAmountRounded = item.IsDiscountAmountRounded,
                Currency = item.Currency,
            });
    }

    protected virtual async Task CalculatePricesAsync(IList<PurchasedProductLine> lines)
    {
        if (lines.Count == 0)
        {
            return;
        }

        var currencies = await _currencyService.GetAllCurrenciesAsync();

        foreach (var line in lines)
        {
            CalculatePrices(line, currencies.FirstOrDefault(x => x.Code == line.Currency));
        }
    }

    /// <summary>
    /// Computes the line's prices the way <see cref="DefaultCustomerOrderTotalsCalculator"/> computes them for an order line item.
    /// A project that replaces the calculator should override this method too.
    /// </summary>
    protected virtual void CalculatePrices(PurchasedProductLine line, Currency currency)
    {
        var price = currency?.RoundingPolicy.RoundMoney(line.Price, currency) ?? line.Price;
        var placedPrice = line.Price - line.DiscountAmount;
        var taxFactor = 1 + line.TaxPercentRate;

        line.PriceWithTax = price * taxFactor;
        line.PlacedPrice = currency?.RoundingPolicy.RoundMoney(placedPrice, currency) ?? placedPrice;
        line.PlacedPriceWithTax = line.PlacedPrice * taxFactor;
    }
}
