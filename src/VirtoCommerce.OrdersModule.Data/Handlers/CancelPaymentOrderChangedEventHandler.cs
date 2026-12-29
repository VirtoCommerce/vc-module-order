using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Jobs;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.DistributedLock;
using VirtoCommerce.Platform.Core.Events;
using VirtoCommerce.Platform.Core.Jobs;

namespace VirtoCommerce.OrdersModule.Data.Handlers
{
    public class CancelPaymentOrderChangedEventHandler : IEventHandler<OrderChangedEvent>
    {
        private readonly ICustomerOrderService _orderService;
        private readonly IDistributedLockService _distributedLockService;
        private readonly PaymentDistributedLockOptions _lockOptions;
        private readonly ILogger<CancelPaymentOrderChangedEventHandler> _logger;

        public CancelPaymentOrderChangedEventHandler(
            ICustomerOrderService customerOrderService,
            IDistributedLockService distributedLockService,
            IOptions<PaymentDistributedLockOptions> lockOptions,
            ILogger<CancelPaymentOrderChangedEventHandler> logger)
        {
            _orderService = customerOrderService;
            _distributedLockService = distributedLockService;
            _lockOptions = lockOptions?.Value;
            _logger = logger;
        }

        [Obsolete("Use the constructor with IDistributedLockService: without the lock, a cancellation can refund a payment while another refund is in progress.", DiagnosticId = "VC0015", UrlFormat = "https://docs.virtocommerce.org/products/products-virto3-versions/")]
        public CancelPaymentOrderChangedEventHandler(ICustomerOrderService customerOrderService)
            : this(customerOrderService, distributedLockService: null, lockOptions: null, logger: null)
        {
        }

        public virtual Task Handle(OrderChangedEvent message)
        {
            var jobArguments = message.ChangedEntries.SelectMany(GetJobArgumentsForChangedEntry).ToArray();

            if (jobArguments.Any())
            {
                var payload = AbstractTypeFactory<CancelPaymentJobPayload>.TryCreateInstance();
                payload.JobArguments = jobArguments;

                //The static facade, not an injected IBackgroundJob: RegisterEventHandler resolves this handler once
                //from the root provider and holds it for the process lifetime, so it must not capture a Scoped dependency.
                return BackgroundJob.Enqueue<CancelPaymentJobHandler>(payload);
            }
            return Task.CompletedTask;
        }

        public virtual async Task TryToCancelOrderPaymentsAsync(PaymentToCancelJobArgument[] jobArguments)
        {
            foreach (var orderArguments in jobArguments.GroupBy(x => x.CustomerOrderId))
            {
                await OrderPaymentLock.ExecuteAsync(_distributedLockService, _lockOptions, orderArguments.Key,
                    () => CancelOrderPaymentsAsync(orderArguments.Key, orderArguments.ToList()));
            }
        }

        private async Task CancelOrderPaymentsAsync(string orderId, IList<PaymentToCancelJobArgument> jobArguments)
        {
            var order = await _orderService.GetByIdAsync(orderId);
            if (order == null)
            {
                return;
            }

            var hasChanges = false;
            foreach (var jobArgument in jobArguments)
            {
                var paymentToCancel = order.InPayments.FirstOrDefault(x => x.Id.EqualsIgnoreCase(jobArgument.PaymentId));
                if (paymentToCancel != null && !paymentToCancel.IsCancelled)
                {
                    await CancelPaymentAsync(paymentToCancel, order);
                    hasChanges = true;
                }
            }

            if (hasChanges)
            {
                await _orderService.SaveChangesAsync([order]);
            }
        }


        protected virtual PaymentToCancelJobArgument[] GetJobArgumentsForChangedEntry(GenericChangedEntry<CustomerOrder> changedEntry)
        {
            var toCancelPayments = new List<PaymentIn>();
            var isOrderCancelled = !changedEntry.OldEntry.IsCancelled && changedEntry.NewEntry.IsCancelled;
            if (isOrderCancelled)
            {
                toCancelPayments = changedEntry.NewEntry.InPayments?.ToList();
            }
            else
            {
                foreach (var canceledPayment in changedEntry.NewEntry?.InPayments.Where(x => x.CancelledState == CancelledState.Requested))
                {
                    var oldSamePayment = changedEntry.OldEntry?.InPayments.FirstOrDefault(x => x == canceledPayment);
                    if (oldSamePayment != null && oldSamePayment.CancelledState != CancelledState.Completed)
                    {
                        toCancelPayments.Add(canceledPayment);
                    }
                }
            }

            return toCancelPayments.Select(x => PaymentToCancelJobArgument.FromChangedEntry(changedEntry, x)).ToArray();
        }

        protected virtual async Task CancelPaymentAsync(PaymentIn paymentToCancel, CustomerOrder order)
        {
            var previousStatus = paymentToCancel.PaymentStatus;
            var isRefused = false;

            if (paymentToCancel.PaymentStatus == PaymentStatus.Authorized)
            {
                if (paymentToCancel.PaymentMethod != null)
                {
                    var result = await paymentToCancel.PaymentMethod.VoidProcessPaymentAsync(new VoidPaymentRequest { PaymentId = paymentToCancel.Id, OrderId = order.Id, Payment = paymentToCancel, Order = order });
                    isRefused = IsRefused(paymentToCancel, previousStatus, order, result?.IsSuccess == true, result?.ErrorMessage);
                }
            }
            else if (paymentToCancel.PaymentStatus == PaymentStatus.Paid)
            {
                if (paymentToCancel.PaymentMethod != null)
                {
                    var result = await paymentToCancel.PaymentMethod.RefundProcessPaymentAsync(new RefundPaymentRequest { PaymentId = paymentToCancel.Id, OrderId = order.Id, Payment = paymentToCancel, Order = order });
                    isRefused = IsRefused(paymentToCancel, previousStatus, order, result?.IsSuccess == true, result?.ErrorMessage);
                }
            }
            else
            {
                paymentToCancel.PaymentStatus = PaymentStatus.Cancelled;
                paymentToCancel.IsCancelled = true;
                paymentToCancel.CancelledDate = DateTime.UtcNow;
            }

            paymentToCancel.Status = paymentToCancel.PaymentStatus.ToString();
            // A refused cancellation is not completed: the money is still with the merchant. It goes back to Undefined and not to
            // Requested, because saving the order with Requested would start this job again.
            paymentToCancel.CancelledState = isRefused ? CancelledState.Undefined : CancelledState.Completed;
        }

        // A payment method can cancel the payment without setting IsSuccess, so an unchanged status is required as well.
        private bool IsRefused(PaymentIn payment, PaymentStatus previousStatus, CustomerOrder order, bool isSuccess, string errorMessage)
        {
            var isRefused = !isSuccess && payment.PaymentStatus == previousStatus;
            if (isRefused)
            {
                _logger?.LogError("The provider refused to cancel payment {PaymentId} of order {OrderId}: {ErrorMessage}", payment.Id, order.Id, errorMessage);
            }

            return isRefused;
        }
    }

    public class PaymentToCancelJobArgument
    {
        public string CustomerOrderId { get; set; }
        public string PaymentId { get; set; }
        public string StoreId { get; set; }

        public static PaymentToCancelJobArgument FromChangedEntry(GenericChangedEntry<CustomerOrder> changedEntry, PaymentIn payment)
        {
            var result = new PaymentToCancelJobArgument
            {
                CustomerOrderId = changedEntry?.OldEntry.Id,
                PaymentId = payment?.Id,
                StoreId = changedEntry?.NewEntry.StoreId
            };
            return result;
        }
    }
}
