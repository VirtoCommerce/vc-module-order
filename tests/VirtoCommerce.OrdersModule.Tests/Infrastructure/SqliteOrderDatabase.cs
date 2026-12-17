using System;
using System.Collections.ObjectModel;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.OrdersModule.Data.Repositories;

namespace VirtoCommerce.OrdersModule.Tests.Infrastructure;

/// <summary>
/// The real Orders <see cref="OrderDbContext"/> and <see cref="OrderRepository"/> over an in-memory SQLite database,
/// so projections run through real EF translation. The schema comes from the EF model (<c>EnsureCreated</c>), not from
/// the migrations. The connection keeps the database alive; dispose to drop it.
/// </summary>
public sealed class SqliteOrderDatabase : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<OrderDbContext> _options;

    public SqliteOrderDatabase()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _options = new DbContextOptionsBuilder<OrderDbContext>().UseSqlite(_connection).Options;

        using var dbContext = new OrderDbContext(_options);
        dbContext.Database.EnsureCreated();
    }

    public IOrderRepository CreateRepository()
    {
        return new OrderRepository(new OrderDbContext(_options));
    }

    public void SeedOrder(CustomerOrderEntity order, params LineItemEntity[] items)
    {
        order.Id ??= Guid.NewGuid().ToString("N");
        order.Number ??= order.Id;
        order.CustomerName ??= order.CustomerId;
        order.Currency ??= "USD";
        order.Status ??= "New";

        foreach (var item in items)
        {
            item.Id ??= Guid.NewGuid().ToString("N");
            item.Currency ??= order.Currency;
            item.CatalogId ??= "catalog";
            item.Sku ??= item.ProductId;
            item.Name ??= item.ProductId;
        }

        order.Items = new ObservableCollection<LineItemEntity>(items);

        using var dbContext = new OrderDbContext(_options);
        dbContext.Add(order);
        dbContext.SaveChanges();
    }

    public void Dispose()
    {
        _connection.Dispose();
    }
}
