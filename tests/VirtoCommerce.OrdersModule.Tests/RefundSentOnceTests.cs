using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Handlers;
using VirtoCommerce.OrdersModule.Data.Jobs;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.DistributedLock;
using VirtoCommerce.Platform.Core.Events;
using VirtoCommerce.Platform.Core.Jobs;
using VirtoCommerce.StoreModule.Core.Model;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;
using Capture = VirtoCommerce.OrdersModule.Core.Model.Capture;

namespace VirtoCommerce.OrdersModule.Tests
{
    // Joins the collection because the refund handler enqueues through the static BackgroundJob facade.
    [Collection(nameof(BackgroundJobEnqueueTests))]
    [Trait("Category", "Unit")]
    public sealed class RefundSentOnceTests : IDisposable
    {
        private const string OrderId = "order-1";
        private const string LockKey = "CustomerOrder:" + OrderId;

        private readonly TestPaymentMethod _paymentMethod = new();
        private readonly Mock<ICustomerOrderService> _orderService = new();
        private readonly Mock<IStoreService> _storeService = new();
        private readonly Mock<IBackgroundJob> _backgroundJob = new();
        private readonly RecordingLockService _lockService = new();
        private readonly IOptions<PaymentDistributedLockOptions> _lockOptions = Options.Create(new PaymentDistributedLockOptions());
        private readonly List<RefundChangedJobPayload> _enqueuedJobs = [];
        private readonly ServiceProvider _provider;

        private CustomerOrder _savedOrder;
        private int _conflictsLeft;
        private bool _publishesEvents;

        public RefundSentOnceTests()
        {
            _savedOrder = new CustomerOrder
            {
                Id = OrderId,
                StoreId = "store-1",
                InPayments =
                [
                    new PaymentIn
                    {
                        Id = "payment-1",
                        OrderId = OrderId,
                        Status = nameof(PaymentStatus.Paid),
                        PaymentStatus = PaymentStatus.Paid,
                        Sum = 100m,
                        PaymentMethod = _paymentMethod,
                        Refunds = [],
                        Captures = [],
                    },
                ],
            };

            _orderService
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync(() => [Copy(_savedOrder)]);
            _orderService
                .Setup(x => x.SaveChangesAsync(It.IsAny<IList<CustomerOrder>>()))
                .Returns<IList<CustomerOrder>>(SaveAsync);
            _storeService
                .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
                .ReturnsAsync([new Store { Id = "store-1", Settings = [] }]);
            _backgroundJob
                .Setup(x => x.Enqueue<RefundChangedJobHandler>(It.IsAny<object>(), It.IsAny<EnqueueOptions>(), It.IsAny<CancellationToken>()))
                .Callback<object, EnqueueOptions, CancellationToken>((payload, _, _) => _enqueuedJobs.Add((RefundChangedJobPayload)payload))
                .ReturnsAsync("job-id");

            var services = new ServiceCollection();
            services.AddScoped(_ => _backgroundJob.Object);
            _provider = services.BuildServiceProvider();
            BackgroundJob.Initialize(_provider);
        }

        private PaymentIn Payment => _savedOrder.InPayments.Single();

        public void Dispose()
        {
            _provider.Dispose();
        }

        [Theory]
        [InlineData(true, nameof(RefundStatus.Processed))]
        [InlineData(false, nameof(RefundStatus.Rejected))]
        public async Task Refund_WithAReusedTransactionId_SavesTheResultToItsOwnDocument(bool isApproved, string expectedStatus)
        {
            Payment.Refunds.Add(new Refund { Id = "old", Number = "OLD", Amount = 30m, OuterId = "old-transaction", Status = nameof(RefundStatus.Processed) });
            _paymentMethod.Refund = _ => new RefundPaymentRequestResult { IsSuccess = isApproved, NewRefundStatus = RefundStatus.Processed, OuterId = "new-transaction" };

            await RefundAsync(20m);

            var old = Payment.Refunds.Single(x => x.Number == "OLD");
            old.Status.Should().Be(nameof(RefundStatus.Processed));
            old.OuterId.Should().Be("old-transaction");
            Payment.Refunds.Single(x => x.Number != "OLD").Status.Should().Be(expectedStatus);
        }

        [Fact]
        public async Task Refund_WithoutATransactionId_KeepsAnotherRefundWithAnUnknownResult()
        {
            Payment.Refunds.Add(new Refund { Id = "old", Number = "OLD", Amount = 30m, Status = nameof(RefundStatus.Pending) });

            await RefundAsync(20m);

            Payment.Refunds.Should().HaveCount(2);
            var old = Payment.Refunds.Single(x => x.Number == "OLD");
            old.Amount.Should().Be(30m);
            old.Status.Should().Be(nameof(RefundStatus.Pending));
            Payment.Refunds.Single(x => x.Number != "OLD").Status.Should().Be(nameof(RefundStatus.Processed));
        }

        [Fact]
        public async Task Capture_WithAReusedTransactionId_SavesTheResultToItsOwnDocument()
        {
            Payment.Captures.Add(new Capture { Id = "old", Number = "OLD", Amount = 30m, OuterId = "old-transaction", Status = "Processed" });
            _paymentMethod.CaptureResult = new CapturePaymentRequestResult { IsSuccess = false, ErrorMessage = "Declined" };

            await CreateFlowService().CapturePaymentAsync(new CaptureOrderPaymentRequest { OrderId = OrderId, PaymentId = "payment-1", Amount = 20m });

            Payment.Captures.Single(x => x.Number == "OLD").Status.Should().Be("Processed");
            Payment.Captures.Single(x => x.Number != "OLD").Status.Should().Be("Rejected");
        }

        [Theory]
        [InlineData(nameof(RefundStatus.Rejected))]
        [InlineData(nameof(RefundStatus.Pending))]
        public async Task Refund_RetriedWithAnotherAmount_IsSentOnce(string previousStatus)
        {
            _publishesEvents = true;
            Payment.Refunds.Add(new Refund { Id = "refund-1", Number = "R1", TransactionId = "transaction-1", Amount = 30m, Status = previousStatus });
            _paymentMethod.Refund = _ => new RefundPaymentRequestResult { IsSuccess = true, NewRefundStatus = RefundStatus.Pending };

            await RefundAsync(20m, "transaction-1");
            await RunEnqueuedJobsAsync();

            Payment.Refunds.Should().ContainSingle().Which.Amount.Should().Be(20m);
            _paymentMethod.RefundRequests.Should().ContainSingle();
        }

        [Fact]
        public async Task RefundEditedByAnOperator_IsStillSentToTheProvider()
        {
            _publishesEvents = true;
            Payment.Refunds.Add(new Refund { Id = "refund-1", Number = "R1", TransactionId = "transaction-1", Amount = 30m, Status = nameof(RefundStatus.Pending) });
            var edited = Copy(_savedOrder);
            edited.InPayments.Single().Refunds.Single().Amount = 25m;

            await SaveAsync([edited]);
            await RunEnqueuedJobsAsync();

            _paymentMethod.RefundRequests.Should().ContainSingle().Which.AmountToRefund.Should().Be(25m);
            Payment.Refunds.Single().Status.Should().Be(nameof(RefundStatus.Processed));
        }

        [Fact]
        public async Task RefundJob_ReadsAndSendsUnderTheLockOfTheRefundFlow()
        {
            Payment.Refunds.Add(new Refund { Id = "refund-1", Number = "R1", Amount = 30m, Status = nameof(RefundStatus.Pending) });
            // The refund flow holds the lock and finishes the refund before the job gets it.
            _lockService.BeforeAction = () => Payment.Refunds.Single().Status = nameof(RefundStatus.Processed);

            await CreateRefundHandler().ProcessRefundChangesAsync([new RefundChangedJobArgument { CustomerOrderId = OrderId, PaymentId = "payment-1", RefundId = "refund-1" }]);

            _lockService.Keys.Should().Equal(LockKey);
            _paymentMethod.RefundRequests.Should().BeEmpty();
        }

        [Fact]
        public async Task RefundJob_OrderChangedMeanwhile_SavesTheResultWithoutSendingAgain()
        {
            Payment.Refunds.Add(new Refund { Id = "refund-1", Number = "R1", Amount = 30m, Status = nameof(RefundStatus.Pending) });
            _conflictsLeft = 1;

            await CreateRefundHandler().ProcessRefundChangesAsync([new RefundChangedJobArgument { CustomerOrderId = OrderId, PaymentId = "payment-1", RefundId = "refund-1" }]);

            _paymentMethod.RefundRequests.Should().ContainSingle();
            Payment.Refunds.Single().Status.Should().Be(nameof(RefundStatus.Processed));
        }

        [Theory]
        [InlineData(PaymentStatus.Paid)]
        [InlineData(PaymentStatus.Authorized)]
        public async Task Cancel_RefusedByTheProvider_IsNotCompletedAndCanBeRequestedAgain(PaymentStatus status)
        {
            SetPaymentToCancel(status);
            _paymentMethod.Refund = _ => new RefundPaymentRequestResult { IsSuccess = false, ErrorMessage = "Refused" };
            _paymentMethod.Void = _ => new VoidPaymentRequestResult { IsSuccess = false, ErrorMessage = "Refused" };

            await CancelAsync();

            Payment.CancelledState.Should().Be(CancelledState.Undefined);
            Payment.Status.Should().Be(status.ToString());
        }

        [Theory]
        [InlineData(true)]
        // An older payment method can cancel the payment and leave IsSuccess unset.
        [InlineData(false)]
        public async Task Cancel_DoneByTheProvider_IsCompleted(bool isSuccess)
        {
            SetPaymentToCancel(PaymentStatus.Paid);
            _paymentMethod.Refund = request =>
            {
                ((PaymentIn)request.Payment).PaymentStatus = PaymentStatus.Refunded;
                return new RefundPaymentRequestResult { IsSuccess = isSuccess };
            };

            await CancelAsync();

            Payment.CancelledState.Should().Be(CancelledState.Completed);
            Payment.Status.Should().Be(nameof(PaymentStatus.Refunded));
        }

        [Fact]
        public async Task Cancel_ReadsAndRefundsUnderTheLockOfTheRefundFlow()
        {
            SetPaymentToCancel(PaymentStatus.Paid);

            await CancelAsync();

            _lockService.Keys.Should().Equal(LockKey);
            _paymentMethod.RefundRequests.Should().ContainSingle();
        }

        private void SetPaymentToCancel(PaymentStatus status)
        {
            Payment.PaymentStatus = status;
            Payment.Status = status.ToString();
            Payment.CancelledState = CancelledState.Requested;
        }

        private Task CancelAsync()
        {
            return CreateCancelHandler().TryToCancelOrderPaymentsAsync([new PaymentToCancelJobArgument { CustomerOrderId = OrderId, PaymentId = "payment-1" }]);
        }

        private Task<RefundOrderPaymentResult> RefundAsync(decimal amount, string transactionId = null)
        {
            return CreateFlowService().RefundPaymentAsync(new RefundOrderPaymentRequest { OrderId = OrderId, PaymentId = "payment-1", TransactionId = transactionId, Amount = amount });
        }

        private async Task RunEnqueuedJobsAsync()
        {
            foreach (var job in _enqueuedJobs.ToArray())
            {
                await CreateRefundHandler().ProcessRefundChangesAsync(job.JobArguments);
            }
        }

        private PaymentFlowService CreateFlowService()
        {
            var validator = new Mock<IValidator<OrderPaymentInfo>>();
            validator
                .Setup(x => x.ValidateAsync(It.IsAny<ValidationContext<OrderPaymentInfo>>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ValidationResult());
            var numberGenerator = new Mock<ITenantUniqueNumberGenerator>();
            numberGenerator.Setup(x => x.GenerateNumber(It.IsAny<string>(), It.IsAny<string>())).Returns("NEW");

            return new PaymentFlowService(_orderService.Object, Mock.Of<IPaymentService>(), _storeService.Object, validator.Object, numberGenerator.Object, _lockOptions, _lockService);
        }

        private RefundChangedOrderChangedEventHandler CreateRefundHandler()
        {
            return new RefundChangedOrderChangedEventHandler(_orderService.Object, _storeService.Object, _lockService, _lockOptions);
        }

        private CancelPaymentOrderChangedEventHandler CreateCancelHandler()
        {
            return new CancelPaymentOrderChangedEventHandler(_orderService.Object, _lockService, _lockOptions, NullLogger<CancelPaymentOrderChangedEventHandler>.Instance);
        }

        // Saves like CustomerOrderService: a changed order is refused once per expected conflict, and the event follows the save.
        private async Task SaveAsync(IList<CustomerOrder> orders)
        {
            if (_conflictsLeft > 0)
            {
                _conflictsLeft--;
                throw new DbUpdateConcurrencyException("The order has been modified by another user.");
            }

            var oldOrder = _savedOrder;
            _savedOrder = Copy(orders.Single());

            if (_publishesEvents)
            {
                await CreateRefundHandler().Handle(new OrderChangedEvent([new GenericChangedEntry<CustomerOrder>(Copy(_savedOrder), oldOrder, EntryState.Modified)]));
            }
        }

        private static CustomerOrder Copy(CustomerOrder order)
        {
            var result = (CustomerOrder)order.Clone();
            result.InPayments = order.InPayments.Select(payment =>
            {
                var paymentCopy = (PaymentIn)payment.Clone();
                paymentCopy.PaymentMethod = payment.PaymentMethod;
                paymentCopy.Refunds = payment.Refunds.Select(x => (Refund)x.Clone()).ToList();
                paymentCopy.Captures = payment.Captures.Select(x => (Capture)x.Clone()).ToList();
                return paymentCopy;
            }).ToList();

            return result;
        }

        private sealed class RecordingLockService : IDistributedLockService
        {
            public List<string> Keys { get; } = [];

            public Action BeforeAction { get; set; }

            public T Execute<T>(string resourceKey, Func<T> resolver, TimeSpan? lockTimeout = null, TimeSpan? tryLockTimeout = null, TimeSpan? retryInterval = null, CancellationToken? cancellationToken = null)
            {
                throw new NotSupportedException();
            }

            public Task<T> ExecuteAsync<T>(string resourceKey, Func<Task<T>> resolver, TimeSpan? lockTimeout = null, TimeSpan? tryLockTimeout = null, TimeSpan? retryInterval = null, CancellationToken? cancellationToken = null)
            {
                Keys.Add(resourceKey);
                BeforeAction?.Invoke();
                return resolver();
            }
        }

        private sealed class TestPaymentMethod() : PaymentMethod("test"), ISupportRefundFlow, ISupportCaptureFlow
        {
            public override PaymentMethodType PaymentMethodType => PaymentMethodType.Unknown;

            public override PaymentMethodGroupType PaymentMethodGroupType => PaymentMethodGroupType.Alternative;

            public List<RefundPaymentRequest> RefundRequests { get; } = [];

            public Func<RefundPaymentRequest, RefundPaymentRequestResult> Refund { get; set; } =
                _ => new RefundPaymentRequestResult { IsSuccess = true, NewRefundStatus = RefundStatus.Processed };

            public Func<VoidPaymentRequest, VoidPaymentRequestResult> Void { get; set; } = _ => new VoidPaymentRequestResult { IsSuccess = true };

            public CapturePaymentRequestResult CaptureResult { get; set; }

            public override Task<RefundPaymentRequestResult> RefundProcessPaymentAsync(RefundPaymentRequest request, CancellationToken cancellationToken = default)
            {
                RefundRequests.Add(request);
                return Task.FromResult(Refund(request));
            }

            public override Task<VoidPaymentRequestResult> VoidProcessPaymentAsync(VoidPaymentRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(Void(request));
            }

            public override Task<CapturePaymentRequestResult> CaptureProcessPaymentAsync(CapturePaymentRequest request, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(CaptureResult);
            }
        }
    }
}
