using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Threading.Tasks;
using FluentAssertions;
using FluentValidation;
using Moq;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    /// <summary>
    /// A payment callback must be applied to the order it was issued for: order numbers are not unique.
    /// </summary>
    [Trait("Category", "Unit")]
    public class PaymentCallbackOrderResolutionTests
    {
        private readonly Mock<ICustomerOrderService> _customerOrderServiceMock = new();
        private readonly Mock<ICustomerOrderSearchService> _searchServiceMock = new();

        private sealed class TestablePaymentService(ICustomerOrderService customerOrderService, ICustomerOrderSearchService searchService)
            : CustomerOrderPaymentService(Mock.Of<IStoreService>(), customerOrderService, searchService, Mock.Of<IValidator<CustomerOrder>>())
        {
            public Task<CustomerOrder> Resolve(string orderId) =>
                GetCustomerOrder(new PaymentParameters { OrderId = orderId, Parameters = new NameValueCollection() });
        }

        private TestablePaymentService CreateService() => new(_customerOrderServiceMock.Object, _searchServiceMock.Object);

        private void SetupOrdersById(params CustomerOrder[] orders)
        {
            _customerOrderServiceMock
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync((IList<string> ids, string _, bool _) => Array.FindAll(orders, x => ids.Contains(x.Id)));
        }

        private void SetupOrdersByNumber(params CustomerOrder[] orders)
        {
            _searchServiceMock
                .Setup(x => x.SearchAsync(It.IsAny<CustomerOrderSearchCriteria>(), It.IsAny<bool>()))
                .ReturnsAsync((CustomerOrderSearchCriteria criteria, bool _) =>
                {
                    var matches = Array.FindAll(orders, x => x.Number == criteria.Number);
                    return new CustomerOrderSearchResult { TotalCount = matches.Length, Results = matches[..Math.Min(matches.Length, criteria.Take)] };
                });
        }

        [Fact]
        public async Task GetCustomerOrder_IdOfAnOrderAndNumberOfAnother_ReturnsOrderWithThatId()
        {
            // Arrange: a newer order whose number equals the id of the order being paid
            var paidOrder = new CustomerOrder { Id = "order-id", Number = "CO-1" };
            var plantedOrder = new CustomerOrder { Id = "planted", Number = "order-id" };
            SetupOrdersById(paidOrder, plantedOrder);
            SetupOrdersByNumber(paidOrder, plantedOrder);

            // Act
            var result = await CreateService().Resolve("order-id");

            // Assert
            result.Should().BeSameAs(paidOrder);
        }

        [Fact]
        public async Task GetCustomerOrder_NumberOfSeveralOrders_Throws()
        {
            // Arrange
            SetupOrdersById();
            SetupOrdersByNumber(new CustomerOrder { Id = "store-a-order", Number = "CO-1" }, new CustomerOrder { Id = "store-b-order", Number = "CO-1" });

            // Act
            var act = () => CreateService().Resolve("CO-1");

            // Assert
            await act.Should().ThrowAsync<InvalidOperationException>();
        }

        [Fact]
        public async Task GetCustomerOrder_UniqueNumber_ReturnsTheOrder()
        {
            // Arrange
            var order = new CustomerOrder { Id = "order-id", Number = "CO-1" };
            SetupOrdersById(order);
            SetupOrdersByNumber(order);

            // Act
            var result = await CreateService().Resolve("CO-1");

            // Assert
            result.Should().BeSameAs(order);
        }
    }
}
