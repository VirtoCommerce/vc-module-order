using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Authorization;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    [Trait("Category", "Unit")]
    public class OrderModulePaymentsControllerTests
    {
        private readonly Mock<IPaymentDataProtectionService> _paymentServiceMock = new();
        private readonly Mock<IAuthorizationService> _authorizationServiceMock = new();
        private readonly Mock<ICustomerOrderService> _customerOrderServiceMock = new();
        private readonly Mock<IValidator<PaymentIn>> _paymentInValidatorMock = new();
        private readonly Mock<ISettingsManager> _settingsManagerMock = new();
        private readonly Mock<IPaymentFlowService> _paymentFlowServiceMock = new();

        private OrderModulePaymentsController CreateController()
        {
            var controller = new OrderModulePaymentsController(
                _paymentServiceMock.Object,
                _authorizationServiceMock.Object,
                _customerOrderServiceMock.Object,
                _paymentInValidatorMock.Object,
                _settingsManagerMock.Object,
                _paymentFlowServiceMock.Object)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) },
                },
            };

            return controller;
        }

        private void SetupAuthorization(bool succeeded)
        {
            _authorizationServiceMock
                .Setup(x => x.AuthorizeAsync(
                    It.IsAny<ClaimsPrincipal>(),
                    It.IsAny<object>(),
                    It.Is<IEnumerable<IAuthorizationRequirement>>(r => r.OfType<OrderAuthorizationRequirement>()
                        .Any(req => req.Permission == ModuleConstants.Security.Permissions.Delete))))
                .ReturnsAsync(succeeded ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        }

        [Fact]
        public async Task DeleteOrderPaymentsByIds_NullIds_ReturnsBadRequestAndDeletesNothing()
        {
            // Arrange
            var controller = CreateController();

            // Act
            var result = await controller.DeleteOrderPaymentsByIds(null);

            // Assert
            result.Should().BeOfType<BadRequestObjectResult>();
            _paymentServiceMock.Verify(x => x.SearchAsync(It.IsAny<PaymentSearchCriteria>()), Times.Never);
            _paymentServiceMock.Verify(x => x.DeleteAsync(It.IsAny<string[]>()), Times.Never);
        }

        [Fact]
        public async Task DeleteOrderPaymentsByIds_EmptyIds_ReturnsBadRequestAndDeletesNothing()
        {
            // Arrange
            var controller = CreateController();

            // Act
            var result = await controller.DeleteOrderPaymentsByIds([]);

            // Assert
            result.Should().BeOfType<BadRequestObjectResult>();
            _paymentServiceMock.Verify(x => x.SearchAsync(It.IsAny<PaymentSearchCriteria>()), Times.Never);
            _paymentServiceMock.Verify(x => x.DeleteAsync(It.IsAny<string[]>()), Times.Never);
        }

        [Fact]
        public async Task DeleteOrderPaymentsByIds_UserWithoutDeletePermission_ReturnsForbidAndDeletesNothing()
        {
            // Arrange
            SetupAuthorization(succeeded: false);
            var controller = CreateController();

            // Act
            var result = await controller.DeleteOrderPaymentsByIds(["payment-1"]);

            // Assert
            result.Should().BeOfType<ForbidResult>();
            _paymentServiceMock.Verify(x => x.SearchAsync(It.IsAny<PaymentSearchCriteria>()), Times.Never);
            _paymentServiceMock.Verify(x => x.DeleteAsync(It.IsAny<string[]>()), Times.Never);
        }

        [Fact]
        public async Task DeleteOrderPaymentsByIds_UserWithDeletePermission_DeletesOnlyRequestedPayments()
        {
            // Arrange
            SetupAuthorization(succeeded: true);
            var requestedIds = new[] { "payment-1", "payment-2" };
            _paymentServiceMock
                .Setup(x => x.SearchAsync(It.Is<PaymentSearchCriteria>(c => c.Ids == requestedIds)))
                .ReturnsAsync(new PaymentSearchResult
                {
                    Results = [.. requestedIds.Select(id => new PaymentIn { Id = id })],
                });
            var controller = CreateController();

            // Act
            var result = await controller.DeleteOrderPaymentsByIds(requestedIds);

            // Assert
            result.Should().BeOfType<OkResult>();
            _paymentServiceMock.Verify(x => x.DeleteAsync(
                It.Is<string[]>(ids => ids.SequenceEqual(requestedIds))), Times.Once);
        }

        [Fact]
        public async Task DeleteOrderPaymentsByIds_MoreIdsThanDefaultPageSize_SearchesForAllOfThem()
        {
            // Arrange
            SetupAuthorization(succeeded: true);
            var requestedIds = Enumerable.Range(1, 25).Select(i => $"payment-{i}").ToArray();
            _paymentServiceMock
                .Setup(x => x.SearchAsync(It.Is<PaymentSearchCriteria>(c => c.Take >= requestedIds.Length)))
                .ReturnsAsync(new PaymentSearchResult
                {
                    Results = [.. requestedIds.Select(id => new PaymentIn { Id = id })],
                });
            var controller = CreateController();

            // Act
            var result = await controller.DeleteOrderPaymentsByIds(requestedIds);

            // Assert
            result.Should().BeOfType<OkResult>();
            _paymentServiceMock.Verify(x => x.DeleteAsync(
                It.Is<string[]>(ids => ids.SequenceEqual(requestedIds))), Times.Once);
        }
    }
}
