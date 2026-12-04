using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using DinkToPdf;
using DinkToPdf.Contracts;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Authorization;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.Platform.Caching;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.ChangeLog;
using VirtoCommerce.Platform.Core.Json;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    [Trait("Category", "Unit")]
    public class OrderModuleControllerSecurityTests
    {
        private const string OrderId = "order-1";
        private const string AllowedStoreId = "allowed-store";
        private const string OtherStoreId = "other-store";

        private readonly Mock<ICustomerOrderService> _customerOrderServiceMock = new();
        private readonly Mock<ICustomerOrderDataProtectionService> _dataProtectionServiceMock = new();
        private readonly Mock<IChangeLogSearchService> _changeLogSearchServiceMock = new();
        private readonly Mock<IAuthorizationService> _authorizationServiceMock = new();
        private readonly Mock<ISettingsManager> _settingsManagerMock = new();
        private readonly Mock<ICustomerOrderStatisticService> _statisticServiceMock = new();

        public OrderModuleControllerSecurityTests()
        {
            SetupSetting(ModuleConstants.Settings.General.CustomerOrderValidation, false);
            SetupSetting(ModuleConstants.Settings.General.DashboardStatisticsEnabled, true);
            SetupSetting(ModuleConstants.Settings.General.DashboardStatisticsRangeMonths, 12);

            // Order:update is granted for orders of the allowed store only
            _authorizationServiceMock
                .Setup(x => x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object>(), It.IsAny<IEnumerable<IAuthorizationRequirement>>()))
                .ReturnsAsync((ClaimsPrincipal _, object resource, IEnumerable<IAuthorizationRequirement> _) =>
                    resource is CustomerOrder order && order.StoreId == AllowedStoreId
                        ? AuthorizationResult.Success()
                        : AuthorizationResult.Failed());
        }

        private sealed class TestableOrderModuleController(
            ICustomerOrderService customerOrderService,
            ICustomerOrderDataProtectionService customerOrderDataProtectionService,
            IPlatformMemoryCache platformMemoryCache,
            ICustomerOrderStatisticService customerOrderStatisticService,
            IChangeLogSearchService changeLogSearchService,
            IAuthorizationService authorizationService,
            ISettingsManager settingsManager)
            : OrderModuleController(
                customerOrderService,
                searchService: null,
                customerOrderDataProtectionService,
                storeService: null,
                numberGenerator: null,
                platformMemoryCache,
                customerOrderStatisticService,
                customerOrderBuilder: null,
                cartService: null,
                changeLogSearchService,
                notificationTemplateRenderer: null,
                notificationSearchService: null,
                totalsCalculator: null,
                authorizationService,
                converter: Mock.Of<IConverter>(),
                configuration: null,
                htmlToPdfOptions: Options.Create(new HtmlToPdfOptions()),
                outputJsonSerializerSettings: Options.Create(new OutputJsonSerializerSettings()),
                customerOrderValidator: Mock.Of<IValidator<CustomerOrder>>(),
                settingsManager,
                paymentRequestConverter: null,
                customerOrderPaymentService: null)
        {
            public HtmlToPdfDocument GetPdfDocument(string html) => CreatePdfDocument(html);
        }

        private TestableOrderModuleController CreateController()
        {
            return new TestableOrderModuleController(
                _customerOrderServiceMock.Object,
                _dataProtectionServiceMock.Object,
                Mock.Of<IPlatformMemoryCache>(),
                _statisticServiceMock.Object,
                _changeLogSearchServiceMock.Object,
                _authorizationServiceMock.Object,
                _settingsManagerMock.Object)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) },
                },
            };
        }

        private void SetupSetting(SettingDescriptor descriptor, object value)
        {
            _settingsManagerMock
                .Setup(x => x.GetObjectSettingAsync(descriptor.Name, It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new ObjectSettingEntry { Name = descriptor.Name, Value = value });
        }

        private static CustomerOrder StoredOrder() => new() { Id = OrderId, StoreId = AllowedStoreId, Number = "CO-1" };

        private void SetupStoredOrder(CustomerOrder order)
        {
            _customerOrderServiceMock
                .Setup(x => x.GetAsync(It.Is<IList<string>>(ids => ids.Contains(order.Id)), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync([order]);
            _dataProtectionServiceMock
                .Setup(x => x.GetAsync(It.Is<IList<string>>(ids => ids.Contains(order.Id)), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(() => [(CustomerOrder)order.Clone()]);
        }

        // ORDER-16

        [Fact]
        public async Task UpdateOrder_BodyMovesOrderToStoreOutsideScope_ReturnsForbidAndDoesNotSave()
        {
            // Arrange
            SetupStoredOrder(StoredOrder());
            var body = StoredOrder();
            body.StoreId = OtherStoreId;

            // Act
            var result = await CreateController().UpdateOrder(body);

            // Assert
            result.Should().BeOfType<ForbidResult>();
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
        }

        [Fact]
        public async Task UpdateOrder_BodyStaysInScope_Saves()
        {
            // Arrange
            SetupStoredOrder(StoredOrder());

            // Act
            var result = await CreateController().UpdateOrder(StoredOrder());

            // Assert
            result.Should().BeOfType<NoContentResult>();
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Once);
        }

        // ORDER-20

        [Fact]
        public async Task PatchOrder_PatchReplacesId_ReturnsBadRequestAndDoesNotSave()
        {
            // Arrange
            SetupStoredOrder(StoredOrder());
            var patch = new JsonPatchDocument<CustomerOrder>();
            patch.Replace(x => x.Id, "order-of-another-store");

            // Act
            var result = await CreateController().PatchOrder(OrderId, patch);

            // Assert
            result.Should().BeOfType<BadRequestObjectResult>();
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
        }

        [Fact]
        public async Task PatchOrder_PatchMovesOrderToStoreOutsideScope_ReturnsForbidAndDoesNotSave()
        {
            // Arrange
            SetupStoredOrder(StoredOrder());
            var patch = new JsonPatchDocument<CustomerOrder>();
            patch.Replace(x => x.StoreId, OtherStoreId);

            // Act
            var result = await CreateController().PatchOrder(OrderId, patch);

            // Assert
            result.Should().BeOfType<ForbidResult>();
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
        }

        [Fact]
        public async Task PatchOrder_AllowedChange_Saves()
        {
            // Arrange
            SetupStoredOrder(StoredOrder());
            var patch = new JsonPatchDocument<CustomerOrder>();
            patch.Replace(x => x.Comment, "new comment");

            // Act
            var result = await CreateController().PatchOrder(OrderId, patch);

            // Assert
            result.Should().BeOfType<NoContentResult>();
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.Is<IList<CustomerOrder>>(orders => orders.Single().Comment == "new comment")), Times.Once);
        }

        // ORDER-21

        [Fact]
        public async Task PatchOrder_TestOperationOnHiddenPrice_DoesNotSeeStoredPrice()
        {
            // Arrange: the raw order holds the price, the data protection service hides it from this caller
            var storedOrder = StoredOrder();
            storedOrder.Total = 1234.56m;
            _customerOrderServiceMock
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync([storedOrder]);
            _dataProtectionServiceMock
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(() => [new CustomerOrder { Id = OrderId, StoreId = AllowedStoreId, Total = 0m, WithPrices = false }]);

            var patch = new JsonPatchDocument<CustomerOrder>();
            patch.Test(x => x.Total, 1234.56m);

            // Act
            var result = await CreateController().PatchOrder(OrderId, patch);

            // Assert: the test operation runs against the redacted order, so it cannot confirm the hidden price
            var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
            badRequest.Value.ToString().Should().NotContain("1234.56");
            _dataProtectionServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
        }

        // ORDER-06, ORDER-17, ORDER-18, ORDER-19

        private static OperationLog PriceChange() => new()
        {
            ObjectId = OrderId,
            ObjectType = nameof(CustomerOrder),
            Detail = "The CustomerOrder CO-1 property 'Total' changed from '120.0000' to '150.0000'",
        };

        private static OperationLog StatusChange() => new()
        {
            ObjectId = OrderId,
            ObjectType = nameof(CustomerOrder),
            Detail = "The CustomerOrder CO-1 property 'Status' changed from 'New' to 'Processing'",
        };

        private void SetupChangeLog(bool canReadPrices)
        {
            SetupStoredOrder(StoredOrder());
            _dataProtectionServiceMock.Setup(x => x.CanReadPricesAsync(It.IsAny<CustomerOrder>())).ReturnsAsync(canReadPrices);
            _changeLogSearchServiceMock
                .Setup(x => x.SearchAsync(It.IsAny<ChangeLogSearchCriteria>()))
                .ReturnsAsync(() => new ChangeLogSearchResult { TotalCount = 2, Results = [PriceChange(), StatusChange()] });
        }

        [Fact]
        public async Task GetOrderChanges_UserCannotReadPrices_HidesPriceValues()
        {
            // Arrange
            SetupChangeLog(canReadPrices: false);

            // Act
            var result = await CreateController().GetOrderChanges(OrderId);

            // Assert
            var logs = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<OperationLog[]>().Subject;
            logs.Select(x => x.Detail).Should().Equal(
                "The CustomerOrder CO-1 property 'Total' changed",
                "The CustomerOrder CO-1 property 'Status' changed from 'New' to 'Processing'");
        }

        [Fact]
        public async Task GetOrderChanges_UserCanReadPrices_ReturnsPriceValues()
        {
            // Arrange
            SetupChangeLog(canReadPrices: true);

            // Act
            var result = await CreateController().GetOrderChanges(OrderId);

            // Assert
            var logs = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeAssignableTo<OperationLog[]>().Subject;
            logs.Select(x => x.Detail).Should().Contain(PriceChange().Detail);
        }

        [Fact]
        public async Task SearchOrderChanges_UserCannotReadPrices_HidesPriceValues()
        {
            // Arrange
            SetupChangeLog(canReadPrices: false);

            // Act
            var result = await CreateController().SearchOrderChanges(new CustomerOrderHistorySearchCriteria { OrderId = OrderId, Keyword = "Total" });

            // Assert
            var searchResult = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<ChangeLogSearchResult>().Subject;
            searchResult.Results.Select(x => x.Detail).Should().NotContain(x => x.Contains("120.0000") || x.Contains("150.0000"));
            searchResult.Results.Should().HaveCount(2);
        }

        // ORDER-14

        [Fact]
        public async Task GetDashboardStatistics_RangeOfCenturies_ReturnsBadRequestAndDoesNotQuery()
        {
            // Act
            var result = await CreateController().GetDashboardStatisticsAsync(new DateTime(1200, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(9000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            // Assert
            result.Result.Should().BeOfType<BadRequestObjectResult>();
            _statisticServiceMock.Verify(x => x.CollectStatisticsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()), Times.Never);
        }

        [Fact]
        public async Task GetDashboardStatistics_StartAfterEnd_ReturnsBadRequest()
        {
            // Act
            var result = await CreateController().GetDashboardStatisticsAsync(new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            // Assert
            result.Result.Should().BeOfType<BadRequestObjectResult>();
        }

        [Fact]
        public async Task GetDashboardStatistics_TwoYears_IsAllowed()
        {
            // Arrange: the dashboard widgets ask for up to 8 quarters
            var cache = new PlatformMemoryCache(
                new MemoryCache(new MemoryCacheOptions()),
                Options.Create(new CachingOptions { CacheEnabled = true }),
                Mock.Of<ILogger<PlatformMemoryCache>>());
            _statisticServiceMock
                .Setup(x => x.CollectStatisticsAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>()))
                .ReturnsAsync(new DashboardStatisticsResult());
            var controller = new TestableOrderModuleController(
                _customerOrderServiceMock.Object,
                _dataProtectionServiceMock.Object,
                cache,
                _statisticServiceMock.Object,
                _changeLogSearchServiceMock.Object,
                _authorizationServiceMock.Object,
                _settingsManagerMock.Object);

            // Act
            var result = await controller.GetDashboardStatisticsAsync(new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            // Assert
            result.Result.Should().BeOfType<OkObjectResult>();
        }

        // ORDER-01

        [Fact]
        public void CreatePdfDocument_BlocksLocalFileAccessAndJavascript()
        {
            // Act
            var document = CreateController().GetPdfDocument("<p>invoice</p>");

            // Assert
            var settings = document.Objects.Should().ContainSingle().Subject;
            settings.LoadSettings.BlockLocalFileAccess.Should().BeTrue();
            settings.WebSettings.EnableJavascript.Should().BeFalse();
        }
    }
}
