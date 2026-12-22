using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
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
    private const int DefaultQueryBatchSize = 1000;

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

        var orders = BuildOrderQuery(repository, request);
        var items = BuildLineItemQuery(repository);
        var lines = new List<PurchasedProductLine>();

        foreach (var batch in productIds.Distinct().Chunk(QueryBatchSize))
        {
            lines.AddRange(await SelectLines(orders, items.Where(x => batch.Contains(x.ProductId))).ToListAsync());
        }

        await CalculatePricesAsync(lines);

        return lines;
    }

    /// <summary>
    /// The most values one query filters by. EF sends each value of a list as its own SQL parameter,
    /// and SQL Server takes at most 2,100 parameters in one command.
    /// </summary>
    protected virtual int QueryBatchSize => DefaultQueryBatchSize;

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

        // No distinct counts: with two of them, SQL Server aggregates the lines once for each.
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
        var lastOrderDates = totals.Select(x => (DateTime?)x.LastOrderDate).Distinct();
        var lastOrderLines = new List<PurchasedProductLine>();

        foreach (var batch in lastOrderDates.Chunk(QueryBatchSize))
        {
            lastOrderLines.AddRange(await SelectLines(orders.Where(x => batch.Contains(x.CreatedDate)), items).ToListAsync());
        }

        await CalculatePricesAsync(lastOrderLines);

        var orderStatuses = await GetOrderStatusesAsync(repository, request);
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
            summary.OrderStatuses = orderStatuses[total.ProductId].Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            summaries.Add(summary);
        }

        return summaries;
    }

    protected virtual async Task<ILookup<string, string>> GetOrderStatusesAsync(IOrderRepository repository, PurchasedProductHistoryRequest request)
    {
        var statuses = await BuildOrderQuery(repository, request)
            .Join(BuildLineItemQuery(repository), order => order.Id, item => item.CustomerOrderId, (order, item) => new { item.ProductId, order.Status })
            .Where(x => !string.IsNullOrEmpty(x.Status))
            .Distinct()
            .ToListAsync();

        return statuses.ToLookup(x => x.ProductId, x => x.Status, StringComparer.OrdinalIgnoreCase);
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

    /// <summary>
    /// When an order is cancelled. The one rule for both the totals, which leave such orders out, and <see cref="PurchasedProductLine.IsCancelled"/>.
    /// </summary>
    protected virtual Expression<Func<CustomerOrderEntity, bool>> IsCancelledOrder()
    {
        // A buyer who cancels an order on the storefront sets only the status, not the flag.
        return x => x.IsCancelled || x.Status == CustomerOrderStatus.Cancelled;
    }

    /// <summary>
    /// When an order line is cancelled. The one rule for both the totals, which leave such lines out, and <see cref="PurchasedProductLine.IsCancelled"/>.
    /// </summary>
    protected virtual Expression<Func<LineItemEntity, bool>> IsCancelledLineItem()
    {
        return x => x.IsCancelled;
    }

    protected virtual IQueryable<CustomerOrderEntity> WhereNotCancelled(IQueryable<CustomerOrderEntity> orders)
    {
        return orders.Where(Negate(IsCancelledOrder()));
    }

    protected virtual IQueryable<LineItemEntity> WhereNotCancelled(IQueryable<LineItemEntity> items)
    {
        return items.Where(Negate(IsCancelledLineItem()));
    }

    protected virtual IQueryable<PurchasedProductLine> SelectLines(IQueryable<CustomerOrderEntity> orders, IQueryable<LineItemEntity> items)
    {
        Expression<Func<CustomerOrderEntity, LineItemEntity, bool, PurchasedProductLine>> selector = (order, item, isCancelled) => new PurchasedProductLine
        {
            OrderId = order.Id,
            OrderNumber = order.Number,
            OrderDate = order.CreatedDate,
            OrderStatus = order.Status,
            IsCancelled = isCancelled,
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
        };

        var order = selector.Parameters[0];
        var item = selector.Parameters[1];
        var isCancelled = Expression.OrElse(Bind(IsCancelledOrder(), order), Bind(IsCancelledLineItem(), item));
        var body = new ParameterReplacer(selector.Parameters[2], isCancelled).Visit(selector.Body);

        return orders.Join(
            items,
            x => x.Id,
            x => x.CustomerOrderId,
            Expression.Lambda<Func<CustomerOrderEntity, LineItemEntity, PurchasedProductLine>>(body, order, item));
    }

    private static Expression<Func<T, bool>> Negate<T>(Expression<Func<T, bool>> predicate)
    {
        return Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);
    }

    private static Expression Bind<T>(Expression<Func<T, bool>> predicate, ParameterExpression parameter)
    {
        return new ParameterReplacer(predicate.Parameters[0], parameter).Visit(predicate.Body);
    }

    private sealed class ParameterReplacer(ParameterExpression parameter, Expression replacement) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node)
        {
            return node == parameter ? replacement : base.VisitParameter(node);
        }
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
