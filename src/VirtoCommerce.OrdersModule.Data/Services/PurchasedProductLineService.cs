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

public class PurchasedProductLineService : IPurchasedProductLineService
{
    private readonly Func<IOrderRepository> _repositoryFactory;
    private readonly IPlatformMemoryCache _platformMemoryCache;
    private readonly ICurrencyService _currencyService;

    public PurchasedProductLineService(Func<IOrderRepository> repositoryFactory, IPlatformMemoryCache platformMemoryCache, ICurrencyService currencyService)
    {
        _repositoryFactory = repositoryFactory;
        _platformMemoryCache = platformMemoryCache;
        _currencyService = currencyService;
    }

    public virtual async Task<IList<PurchasedProductLine>> GetLinesAsync(PurchasedProductLinesRequest request)
    {
        EnsureScope(request);

        var cacheKey = CacheKey.With(GetType(), nameof(GetLinesAsync), request.GetCacheKey());

        var lines = await _platformMemoryCache.GetOrCreateExclusiveAsync(cacheKey, async options =>
        {
            // Attached before the load, so an order saved while it runs expires the entry instead of being missed.
            options.AddExpirationToken(CreateChangeToken(request));

            return await LoadLinesAsync(request);
        });

        return lines.Select(x => x.CloneTyped()).ToList();
    }

    protected virtual void EnsureScope(PurchasedProductLinesRequest request)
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

    protected virtual IChangeToken CreateChangeToken(PurchasedProductLinesRequest request)
    {
        // Expired by the order service on every save or delete of an order of this customer or organization.
        return PurchasedProductLineCacheRegion.CreateChangeToken(request);
    }

    protected virtual async Task<IList<PurchasedProductLine>> LoadLinesAsync(PurchasedProductLinesRequest request)
    {
        using var repository = _repositoryFactory();

        // One projection of the scope's line items: no order graph is loaded, so the cost grows with the number of lines only.
        var lines = await BuildQuery(repository, request)
            .Join(
                repository.LineItems.Where(item => !item.IsGift),
                order => order.Id,
                item => item.CustomerOrderId,
                (order, item) => new PurchasedProductLine
                {
                    OrderId = order.Id,
                    OrderNumber = order.Number,
                    OrderDate = order.CreatedDate,
                    Status = order.Status,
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
                })
            .ToListAsync();

        var currencies = await _currencyService.GetAllCurrenciesAsync();

        foreach (var line in lines)
        {
            CalculatePrices(line, currencies.FirstOrDefault(x => x.Code == line.Currency));
        }

        return lines;
    }

    protected virtual void CalculatePrices(PurchasedProductLine line, Currency currency)
    {
        var placedPrice = line.Price - line.DiscountAmount;

        line.PlacedPrice = currency?.RoundingPolicy.RoundMoney(placedPrice, currency) ?? placedPrice;
        line.PlacedPriceWithTax = line.PlacedPrice * (1 + line.TaxPercentRate);
    }

    protected virtual IQueryable<CustomerOrderEntity> BuildQuery(IOrderRepository repository, PurchasedProductLinesRequest request)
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
}
