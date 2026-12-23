using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CartModule.Core.Services;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.NotificationsModule.Core.Services;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Authorization;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.OrdersModule.Web.Pdf;
using VirtoCommerce.PaymentModule.Data;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.ChangeLog;
using VirtoCommerce.Platform.Core.Json;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;
using Permissions = VirtoCommerce.OrdersModule.Core.ModuleConstants.Security.Permissions;

namespace VirtoCommerce.OrdersModule.Tests;

/// <summary>
/// POST api/order/customerOrders creates orders; a body that carries the Id of a stored order changes that order, so it needs
/// the same authorization as an update, and the response is the order as the caller may read it.
/// </summary>
public class OrderModuleControllerCreateTests
{
    private const string OrderId = "order-1";

    private readonly Mock<ICustomerOrderService> _orderService = new();
    private readonly Mock<ICustomerOrderDataProtectionService> _dataProtection = new();
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly List<(object Resource, string Permission)> _authorizationRequests = [];
    private Func<object, string, bool> _authorize = (_, _) => true;

    public OrderModuleControllerCreateTests()
    {
        _authorization
            .Setup(x => x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object>(), It.IsAny<IEnumerable<IAuthorizationRequirement>>()))
            .ReturnsAsync((ClaimsPrincipal _, object resource, IEnumerable<IAuthorizationRequirement> requirements) =>
            {
                var permission = requirements.OfType<OrderAuthorizationRequirement>().Single().Permission;
                _authorizationRequests.Add((resource, permission));
                return _authorize(resource, permission) ? AuthorizationResult.Success() : AuthorizationResult.Failed();
            });

        _orderService.Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync([]);
        _dataProtection.Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>())).ReturnsAsync([]);
    }

    [Fact]
    public async Task CreateOrder_WithTheIdOfAStoredOrder_CallerMayNotUpdateIt_ReturnsForbid_AndDoesNotSave()
    {
        // Arrange
        SetupStoredOrder(new CustomerOrder { Id = OrderId, StoreId = "other-store" });
        _authorize = (resource, permission) => permission == Permissions.Create;

        // Act
        var result = await GetController().CreateOrder(new CustomerOrder { Id = OrderId, StoreId = "my-store" });

        // Assert
        Assert.IsType<ForbidResult>(result.Result);
        VerifyNotSaved();
    }

    [Fact]
    public async Task CreateOrder_WithTheIdOfAStoredOrder_AuthorizesTheStoredAndTheNewOrderForUpdate()
    {
        // Arrange
        var stored = new CustomerOrder { Id = OrderId, StoreId = "store-a" };
        SetupStoredOrder(stored);
        var body = new CustomerOrder { Id = OrderId, StoreId = "store-b" };
        _authorize = (resource, permission) => !ReferenceEquals(resource, body) || permission != Permissions.Update;

        // Act
        var result = await GetController().CreateOrder(body);

        // Assert
        Assert.IsType<ForbidResult>(result.Result);
        Assert.Contains(_authorizationRequests, x => ReferenceEquals(x.Resource, stored) && x.Permission == Permissions.Update);
        VerifyNotSaved();
    }

    [Fact]
    public async Task CreateOrder_NewOrderOutsideTheCallersCreateScope_ReturnsForbid_AndDoesNotSave()
    {
        // Arrange
        _authorize = (resource, permission) => !(resource is CustomerOrder && permission == Permissions.Create);

        // Act
        var result = await GetController().CreateOrder(new CustomerOrder { StoreId = "other-store" });

        // Assert
        Assert.IsType<ForbidResult>(result.Result);
        VerifyNotSaved();
    }

    [Fact]
    public async Task CreateOrder_ReturnsTheOrderAsTheCallerMayReadIt()
    {
        // Arrange: the saved order is read back through the price protection, not echoed with the prices the save restored
        var body = new CustomerOrder { StoreId = "my-store", Total = 100m };
        _dataProtection
            .Setup(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()))
            .Callback<IList<CustomerOrder>>(orders => orders[0].Id = OrderId)
            .Returns(Task.CompletedTask);
        var readBack = new CustomerOrder { Id = OrderId, StoreId = "my-store", Total = 0m };
        _dataProtection
            .Setup(x => x.GetAsync(It.Is<IList<string>>(ids => ids.Contains(OrderId)), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync([readBack]);

        // Act
        var result = await GetController().CreateOrder(body);

        // Assert
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(readBack, ok.Value);
    }

    private void SetupStoredOrder(CustomerOrder order)
    {
        _orderService
            .Setup(x => x.GetAsync(It.Is<IList<string>>(ids => ids.Contains(order.Id)), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync([order]);
    }

    private void VerifyNotSaved()
    {
        _dataProtection.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
        _orderService.Verify(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()), Times.Never);
    }

    private OrderModuleController GetController()
    {
        var settingsManager = new Mock<ISettingsManager>();
        settingsManager
            .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.CustomerOrderValidation.Name, null, null))
            .ReturnsAsync(new ObjectSettingEntry(ModuleConstants.Settings.General.CustomerOrderValidation) { Value = false });

        return new OrderModuleController(
            _orderService.Object,
            Mock.Of<ICustomerOrderSearchService>(),
            _dataProtection.Object,
            Mock.Of<IStoreService>(),
            Mock.Of<ITenantUniqueNumberGenerator>(),
            Mock.Of<IPlatformMemoryCache>(),
            Mock.Of<ICustomerOrderStatisticService>(),
            Mock.Of<ICustomerOrderBuilder>(),
            Mock.Of<IShoppingCartService>(),
            Mock.Of<IChangeLogSearchService>(),
            Mock.Of<INotificationTemplateRenderer>(),
            Mock.Of<INotificationSearchService>(),
            Mock.Of<ICustomerOrderTotalsCalculator>(),
            _authorization.Object,
            new Lazy<IPdfConversionRunner>(Mock.Of<IPdfConversionRunner>),
            Mock.Of<IConfiguration>(),
            Options.Create(new HtmlToPdfOptions()),
            Options.Create(new OutputJsonSerializerSettings()),
            Mock.Of<IValidator<CustomerOrder>>(),
            settingsManager.Object,
            Mock.Of<IPaymentRequestConverter>(),
            Mock.Of<ICustomerOrderPaymentService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }
}
