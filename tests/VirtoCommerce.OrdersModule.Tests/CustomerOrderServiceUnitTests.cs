using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Caching;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.PaymentModule.Core.Model.Search;
using VirtoCommerce.PaymentModule.Core.Services;
using VirtoCommerce.Platform.Caching;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Domain;
using VirtoCommerce.Platform.Core.Events;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.ShippingModule.Core.Model.Search;
using VirtoCommerce.ShippingModule.Core.Services;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    [Trait("Category", "Unit")]
    public class CustomerOrderServiceUnitTests
    {
        private readonly Mock<IUnitOfWork> _unitOfWorkMock;
        private readonly Mock<IOrderRepository> _orderRepositoryMock;
        private readonly Mock<ITenantUniqueNumberGenerator> _uniqueNumberGeneratorMock;
        private readonly Mock<IStoreService> _storeServiceMock;
        private readonly Mock<IEventPublisher> _eventPublisherMock;
        private readonly Mock<ICustomerOrderTotalsCalculator> _customerOrderTotalsCalculatorMock;
        private readonly Mock<IShippingMethodsSearchService> _shippingMethodsSearchServiceMock;
        private readonly Mock<IPaymentMethodsSearchService> _paymentMethodsSearchServiceMock;
        private readonly Mock<IBlobUrlResolver> _blobUrlResolver;
        private readonly Mock<IValidator<CustomerOrder>> _customerOrderValidatorMock;

        public CustomerOrderServiceUnitTests()
        {
            _unitOfWorkMock = new Mock<IUnitOfWork>();
            _orderRepositoryMock = new Mock<IOrderRepository>();
            _uniqueNumberGeneratorMock = new Mock<ITenantUniqueNumberGenerator>();
            _storeServiceMock = new Mock<IStoreService>();
            _eventPublisherMock = new Mock<IEventPublisher>();
            _customerOrderTotalsCalculatorMock = new Mock<ICustomerOrderTotalsCalculator>();
            _shippingMethodsSearchServiceMock = new Mock<IShippingMethodsSearchService>();
            _paymentMethodsSearchServiceMock = new Mock<IPaymentMethodsSearchService>();
            _blobUrlResolver = new Mock<IBlobUrlResolver>();
            _customerOrderValidatorMock = new Mock<IValidator<CustomerOrder>>();

            // Setup default validator to return success
            _customerOrderValidatorMock
                .Setup(x => x.ValidateAsync(It.IsAny<CustomerOrder>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
        }

        [Fact]
        public async Task GetByIdsAsync_GetThenSaveOrder_ReturnCachedOrder()
        {
            //Arrange
            var id = Guid.NewGuid().ToString();
            var newOrder = new CustomerOrder { Id = id };
            var newOrderEntity = AbstractTypeFactory<CustomerOrderEntity>.TryCreateInstance().FromModel(newOrder, new PrimaryKeyResolvingMap());
            var service = GetCustomerOrderServiceWithPlatformMemoryCache();
            _orderRepositoryMock.Setup(x => x.Add(newOrderEntity))
                .Callback(() =>
                {
                    _orderRepositoryMock.Setup(o => o.GetCustomerOrdersByIdsAsync(new[] { id }, null))
                        .ReturnsAsync(new[] { newOrderEntity });
                });

            //Act
            var nullOrder = await service.GetByIdAsync(id);
            await service.SaveChangesAsync(new[] { newOrder });
            var order = await service.GetByIdAsync(id);

            //Assert
            Assert.NotEqual(nullOrder, order);
        }

        [Fact]
        public async Task SaveChangesAsync_SaveNewOrder_TotalsCalculated()
        {
            //Arrange
            var id = Guid.NewGuid().ToString();
            var newOrder = new CustomerOrder
            {
                Id = id
            };
            var newOrderEntity = AbstractTypeFactory<CustomerOrderEntity>.TryCreateInstance().FromModel(newOrder, new PrimaryKeyResolvingMap());
            var service = GetCustomerOrderServiceWithPlatformMemoryCache();
            _orderRepositoryMock.Setup(x => x.Add(newOrderEntity))
                .Callback(() =>
                {
                    _orderRepositoryMock.Setup(o => o.GetCustomerOrdersByIdsAsync(new[] { id }, null))
                        .ReturnsAsync(new[] { newOrderEntity });
                });

            // Mock totals creation to verify it was called for change OrderChangeEvent.NewEntry
            // PaymentDiscountTotalWithTax property is ot stored in entity and filled only buy Totals calculator
            _customerOrderTotalsCalculatorMock.Setup(x => x.CalculateTotals(It.IsAny<CustomerOrder>()))
                .Callback<CustomerOrder>(x => x.PaymentDiscountTotalWithTax = 10);

            //Act
            await service.SaveChangesAsync(new[] { newOrder });

            //Assert
            _customerOrderTotalsCalculatorMock.Verify(x => x.CalculateTotals(It.Is<CustomerOrder>(order => order == newOrder)), Times.Exactly(2));
            // Here we are ensuring that totals calculation was done for OrderChangeEvent.NewEntry
            _eventPublisherMock.Verify(x => x.Publish(
                It.Is<OrderChangeEvent>(changedEvent => changedEvent.ChangedEntries.First().NewEntry.PaymentDiscountTotalWithTax == 10), It.IsAny<CancellationToken>())
            , Times.Once);
        }

        [Fact]
        public async Task SaveChangesAsync_UpdatingExistingOrder_TotalsCalculated()
        {
            //Arrange
            var id = Guid.NewGuid().ToString();
            var newOrder = new CustomerOrder
            {
                Id = id
            };
            var newOrderEntity = AbstractTypeFactory<CustomerOrderEntity>.TryCreateInstance().FromModel(newOrder, new PrimaryKeyResolvingMap());
            var service = GetCustomerOrderServiceWithPlatformMemoryCache();

            _orderRepositoryMock.Setup(o => o.GetCustomerOrdersByIdsAsync(new[] { id }, It.IsAny<string>()))
                .ReturnsAsync(new[] { newOrderEntity });

            // Mock CalculateTotals to verify it was called for OldEntry and NewEntry in the OrderChangedEvent
            // PaymentDiscountTotalWithTax property is ot stored in entity and filled only buy Totals calculator
            _customerOrderTotalsCalculatorMock.Setup(x => x.CalculateTotals(It.IsAny<CustomerOrder>()))
                .Callback<CustomerOrder>(x => x.PaymentDiscountTotalWithTax = 10);

            //Act
            await service.SaveChangesAsync(new[] { newOrder });

            //Assert
            _customerOrderTotalsCalculatorMock.Verify(x => x.CalculateTotals(It.Is<CustomerOrder>(order => order == newOrder)), Times.Exactly(3));

            // Ensure CalculateTotals is called for OldEntry
            _eventPublisherMock.Verify(x =>
                x.Publish(It.Is<OrderChangedEvent>(changedEvent => changedEvent.ChangedEntries.First().OldEntry.PaymentDiscountTotalWithTax == 10), It.IsAny<CancellationToken>()),
                Times.Once);

            // Ensure CalculateTotals is called for NewEntry
            _eventPublisherMock.Verify(x =>
                x.Publish(It.Is<OrderChangedEvent>(changedEvent => changedEvent.ChangedEntries.First().NewEntry.PaymentDiscountTotalWithTax == 10), It.IsAny<CancellationToken>()),
                Times.Once);
        }


        [Fact]
        public async Task SaveChangesAsync_ExpiresThePurchasedProductHistoryOfTheOrdersCustomerAndOrganization()
        {
            var order = new CustomerOrder { Id = Guid.NewGuid().ToString(), CustomerId = Guid.NewGuid().ToString(), OrganizationId = Guid.NewGuid().ToString() };
            var customerToken = PurchasedProductHistoryCacheRegion.CreateChangeToken(new PurchasedProductHistoryRequest { CustomerId = order.CustomerId });
            var organizationToken = PurchasedProductHistoryCacheRegion.CreateChangeToken(new PurchasedProductHistoryRequest { OrganizationId = order.OrganizationId });
            var otherCustomerToken = PurchasedProductHistoryCacheRegion.CreateChangeToken(new PurchasedProductHistoryRequest { CustomerId = Guid.NewGuid().ToString() });
            var service = GetCustomerOrderServiceWithPlatformMemoryCache();

            await service.SaveChangesAsync(new[] { order });

            Assert.True(customerToken.HasChanged);
            Assert.True(organizationToken.HasChanged);
            Assert.False(otherCustomerToken.HasChanged);
        }

        [Fact]
        public async Task SaveChangesAsync_OrderMovedToAnotherOwner_ExpiresThePurchasedProductHistoryOfThePreviousOwners()
        {
            var id = Guid.NewGuid().ToString();
            var previousOwner = new CustomerOrder { Id = id, CustomerId = Guid.NewGuid().ToString(), OrganizationId = Guid.NewGuid().ToString() };
            var existingEntity = AbstractTypeFactory<CustomerOrderEntity>.TryCreateInstance().FromModel(previousOwner, new PrimaryKeyResolvingMap());
            _orderRepositoryMock.Setup(x => x.GetCustomerOrdersByIdsAsync(new[] { id }, It.IsAny<string>())).ReturnsAsync(new[] { existingEntity });
            var customerToken = PurchasedProductHistoryCacheRegion.CreateChangeToken(new PurchasedProductHistoryRequest { CustomerId = previousOwner.CustomerId });
            var organizationToken = PurchasedProductHistoryCacheRegion.CreateChangeToken(new PurchasedProductHistoryRequest { OrganizationId = previousOwner.OrganizationId });
            var service = GetCustomerOrderServiceWithPlatformMemoryCache();

            await service.SaveChangesAsync(new[] { new CustomerOrder { Id = id, CustomerId = Guid.NewGuid().ToString(), OrganizationId = Guid.NewGuid().ToString() } });

            Assert.True(customerToken.HasChanged);
            Assert.True(organizationToken.HasChanged);
        }

        private CustomerOrderService GetCustomerOrderServiceWithPlatformMemoryCache()
        {
            var memoryCache = new MemoryCache(Options.Create(new MemoryCacheOptions()));
            var platformMemoryCache = new PlatformMemoryCache(memoryCache, Options.Create(new CachingOptions()), new Mock<ILogger<PlatformMemoryCache>>().Object);
            _orderRepositoryMock.Setup(ss => ss.UnitOfWork).Returns(_unitOfWorkMock.Object);

            return GetCustomerOrderService(platformMemoryCache, _orderRepositoryMock.Object);
        }

        private CustomerOrderService GetCustomerOrderService(IPlatformMemoryCache platformMemoryCache, IOrderRepository orderRepository)
        {
            _shippingMethodsSearchServiceMock
                .Setup(x => x.SearchAsync(It.IsAny<ShippingMethodsSearchCriteria>(), It.IsAny<bool>()))
                .ReturnsAsync(new ShippingMethodsSearchResult());

            _paymentMethodsSearchServiceMock
                .Setup(x => x.SearchAsync(It.IsAny<PaymentMethodsSearchCriteria>(), It.IsAny<bool>()))
                .ReturnsAsync(new PaymentMethodsSearchResult());

            _blobUrlResolver
                .Setup(x => x.GetAbsoluteUrl(It.IsAny<string>()))
                .Returns<string>(x => x);

            return new CustomerOrderService(() => orderRepository,
                platformMemoryCache,
                _eventPublisherMock.Object,
                _uniqueNumberGeneratorMock.Object,
                _storeServiceMock.Object,
                _customerOrderTotalsCalculatorMock.Object,
                _shippingMethodsSearchServiceMock.Object,
                _paymentMethodsSearchServiceMock.Object,
                _blobUrlResolver.Object,
                _customerOrderValidatorMock.Object);
        }
    }
}
