using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using FluentValidation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.JsonPatch;
using Microsoft.AspNetCore.Mvc;
using Moq;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Web.Controllers.Api;
using VirtoCommerce.Platform.Core.Settings;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    [Trait("Category", "Unit")]
    public class OrderModulePaymentsControllerSecurityTests
    {
        private const string OwnOrderId = "own-order";
        private const string OtherOrderId = "other-order";
        private const string PaymentId = "payment-1";

        private readonly Mock<IPaymentDataProtectionService> _paymentServiceMock = new();
        private readonly Mock<IAuthorizationService> _authorizationServiceMock = new();
        private readonly Mock<ICustomerOrderService> _customerOrderServiceMock = new();
        private readonly Mock<ISettingsManager> _settingsManagerMock = new();

        public OrderModulePaymentsControllerSecurityTests()
        {
            _settingsManagerMock
                .Setup(x => x.GetObjectSettingAsync(ModuleConstants.Settings.General.CustomerOrderValidation.Name, It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync(new ObjectSettingEntry { Value = false });

            // The caller may update the own order only
            _authorizationServiceMock
                .Setup(x => x.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object>(), It.IsAny<IEnumerable<IAuthorizationRequirement>>()))
                .ReturnsAsync((ClaimsPrincipal _, object resource, IEnumerable<IAuthorizationRequirement> _) =>
                    resource is CustomerOrder { Id: OwnOrderId } ? AuthorizationResult.Success() : AuthorizationResult.Failed());

            _customerOrderServiceMock
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync((IList<string> ids, string _, bool _) => ids.Select(id => new CustomerOrder { Id = id }).ToList());
        }

        private OrderModulePaymentsController CreateController()
        {
            return new OrderModulePaymentsController(
                _paymentServiceMock.Object,
                _authorizationServiceMock.Object,
                _customerOrderServiceMock.Object,
                Mock.Of<IValidator<PaymentIn>>(),
                _settingsManagerMock.Object,
                Mock.Of<IPaymentFlowService>())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) },
                },
            };
        }

        private void SetupStoredPayment(PaymentIn payment)
        {
            _paymentServiceMock
                .Setup(x => x.GetAsync(It.Is<IList<string>>(ids => ids.Contains(payment.Id)), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(() => [(PaymentIn)payment.Clone()]);
        }

        // ORDER-23, ORDER-24

        [Fact]
        public async Task PatchPayment_PatchMovesPaymentToAnotherOrder_ReturnsBadRequestAndDoesNotSave()
        {
            // Arrange
            SetupStoredPayment(new PaymentIn { Id = PaymentId, OrderId = OwnOrderId });
            var patch = new JsonPatchDocument<PaymentIn>();
            patch.Replace(x => x.OrderId, OtherOrderId);
            patch.Replace(x => x.Id, "payment-of-other-order");

            // Act
            var result = await CreateController().PatchPayment(PaymentId, patch);

            // Assert
            result.Should().BeOfType<BadRequestObjectResult>();
            _paymentServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<PaymentIn>>()), Times.Never);
        }

        [Fact]
        public async Task PatchPayment_AllowedChange_Saves()
        {
            // Arrange
            SetupStoredPayment(new PaymentIn { Id = PaymentId, OrderId = OwnOrderId });
            var patch = new JsonPatchDocument<PaymentIn>();
            patch.Replace(x => x.Comment, "new comment");

            // Act
            var result = await CreateController().PatchPayment(PaymentId, patch);

            // Assert
            result.Should().BeOfType<NoContentResult>();
            _paymentServiceMock.Verify(x => x.SaveChangesAsync(It.Is<IList<PaymentIn>>(payments => payments.Single().Comment == "new comment")), Times.Once);
        }

        [Fact]
        public async Task CreatePayment_IdOfPaymentOfAnotherOrder_ReturnsBadRequestAndDoesNotSave()
        {
            // Arrange
            SetupStoredPayment(new PaymentIn { Id = PaymentId, OrderId = OtherOrderId });

            // Act
            var result = await CreateController().CreatePayment(new PaymentIn { Id = PaymentId, OrderId = OwnOrderId });

            // Assert
            result.Result.Should().BeOfType<BadRequestObjectResult>();
            _paymentServiceMock.Verify(x => x.SaveChangesAsync(It.IsAny<IList<PaymentIn>>()), Times.Never);
        }

        // ORDER-22

        [Fact]
        public async Task UpdatePayment_ReturnsPaymentReadThroughDataProtection()
        {
            // Arrange: the stored payment as the caller may see it, with prices hidden
            SetupStoredPayment(new PaymentIn { Id = PaymentId, OrderId = OwnOrderId, Total = 0m, WithPrices = false });

            // The save restores the hidden prices into the posted object
            _paymentServiceMock
                .Setup(x => x.SaveChangesAsync(It.IsAny<IList<PaymentIn>>()))
                .Callback((IList<PaymentIn> payments) => payments.Single().Total = 999.99m)
                .Returns(Task.CompletedTask);

            // Act
            var result = await CreateController().UpdatePayment(new PaymentIn { Id = PaymentId, OrderId = OwnOrderId, WithPrices = false });

            // Assert
            var payment = result.Result.Should().BeOfType<OkObjectResult>().Subject.Value.Should().BeOfType<PaymentIn>().Subject;
            payment.Total.Should().Be(0m);
        }
    }
}
