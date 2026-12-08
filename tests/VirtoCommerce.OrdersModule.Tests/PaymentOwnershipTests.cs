using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.Events;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

/// <summary>
/// A stored payment can only be saved into the order it belongs to.
/// </summary>
[Trait("Category", "Unit")]
public class PaymentOwnershipTests
{
    private const string PaymentId = "payment-1";

    private readonly Mock<ICustomerOrderService> _customerOrderServiceMock = new();

    private Mock<PaymentService> CreateService(PaymentIn storedPayment)
    {
        _customerOrderServiceMock
            .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((IList<string> ids, string _, bool _) => ids.Select(id => new CustomerOrder { Id = id, InPayments = [] }).ToList());

        var service = new Mock<PaymentService>(
            (Func<IOrderRepository>)(() => Mock.Of<IOrderRepository>()),
            Mock.Of<IPlatformMemoryCache>(),
            Mock.Of<IEventPublisher>(),
            _customerOrderServiceMock.Object)
        {
            CallBase = true,
        };

        service
            .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync((IList<string> ids, string _, bool _) => ids.Contains(storedPayment.Id) ? [storedPayment] : []);

        return service;
    }

    [Fact]
    public async Task SaveChanges_StoredPaymentWithAnotherOrderId_ThrowsAndDoesNotSaveAnyOrder()
    {
        // Arrange
        var service = CreateService(new PaymentIn { Id = PaymentId, OrderId = "other-order" });

        // Act
        var act = () => service.Object.SaveChangesAsync([new PaymentIn { Id = PaymentId, OrderId = "own-order" }]);

        // Assert
        await act.Should().ThrowAsync<InvalidOperationException>();
        _customerOrderServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
    }

    [Fact]
    public async Task SaveChanges_PaymentWithoutOrderId_KeepsTheRequiredOrderIdError()
    {
        // Arrange
        var service = CreateService(new PaymentIn { Id = PaymentId, OrderId = "own-order" });

        // Act
        var act = () => service.Object.SaveChangesAsync([new PaymentIn { Id = PaymentId }]);

        // Assert
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task SaveChanges_StoredPaymentOfSameOrder_SavesTheOrder()
    {
        // Arrange
        var service = CreateService(new PaymentIn { Id = PaymentId, OrderId = "own-order" });

        // Act
        await service.Object.SaveChangesAsync([new PaymentIn { Id = PaymentId, OrderId = "own-order" }]);

        // Assert
        _customerOrderServiceMock.Verify(x => x.SaveChangesAsync(It.Is<IList<CustomerOrder>>(orders => orders.Single().Id == "own-order")), Times.Once);
    }
}
