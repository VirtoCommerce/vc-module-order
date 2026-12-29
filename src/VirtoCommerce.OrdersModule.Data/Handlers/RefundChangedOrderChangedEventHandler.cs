using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Polly;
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
using VirtoCommerce.StoreModule.Core.Model;
using VirtoCommerce.StoreModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Data.Handlers
{
    public class RefundChangedOrderChangedEventHandler : IEventHandler<OrderChangedEvent>
    {
        private readonly ICustomerOrderService _orderService;
        private readonly IStoreService _storeService;
        private readonly IDistributedLockService _distributedLockService;
        private readonly PaymentDistributedLockOptions _lockOptions;

        public RefundChangedOrderChangedEventHandler(
            ICustomerOrderService orderService,
            IStoreService storeService,
            IDistributedLockService distributedLockService,
            IOptions<PaymentDistributedLockOptions> lockOptions)
        {
            _orderService = orderService;
            _storeService = storeService;
            _distributedLockService = distributedLockService;
            _lockOptions = lockOptions?.Value;
        }

        [Obsolete("Use the constructor with IDistributedLockService: without the lock, a refund in progress can be sent to the provider again.", DiagnosticId = "VC0015", UrlFormat = "https://docs.virtocommerce.org/products/products-virto3-versions/")]
        public RefundChangedOrderChangedEventHandler(
            ICustomerOrderService orderService,
            IStoreService storeService)
            : this(orderService, storeService, distributedLockService: null, lockOptions: null)
        {
        }

        public virtual Task Handle(OrderChangedEvent message)
        {
            // PaymentFlowService sends the refund it has just saved by itself.
            if (RefundFlowScope.IsActive)
            {
                return Task.CompletedTask;
            }

            var jobArguments = message.ChangedEntries
                .Where(x => x.EntryState == EntryState.Modified)
                .SelectMany(GetJobArgumentsForChangedEntry)
                .ToArray();

            if (jobArguments.Length > 0)
            {
                var payload = AbstractTypeFactory<RefundChangedJobPayload>.TryCreateInstance();
                payload.JobArguments = jobArguments;

                //The static facade, not an injected IBackgroundJob: RegisterEventHandler resolves this handler once
                //from the root provider and holds it for the process lifetime, so it must not capture a Scoped dependency.
                return BackgroundJob.Enqueue<RefundChangedJobHandler>(payload);
            }

            return Task.CompletedTask;
        }

        public virtual async Task ProcessRefundChangesAsync(RefundChangedJobArgument[] jobArguments)
        {
            foreach (var orderArguments in jobArguments.GroupBy(x => x.CustomerOrderId))
            {
                await OrderPaymentLock.ExecuteAsync(_distributedLockService, _lockOptions, orderArguments.Key,
                    () => ProcessOrderRefundChangesAsync(orderArguments.Key, orderArguments.ToList()));
            }
        }

        private async Task ProcessOrderRefundChangesAsync(string orderId, IList<RefundChangedJobArgument> jobArguments)
        {
            var order = await _orderService.GetByIdAsync(orderId);
            if (order == null)
            {
                return;
            }

            var processedRefunds = new List<(RefundChangedJobArgument Argument, RefundPaymentRequestResult Result)>();

            foreach (var argument in jobArguments)
            {
                var result = await SendRefundChangeAsync(order, argument);
                if (result != null)
                {
                    processedRefunds.Add((argument, result));
                }
            }

            if (processedRefunds.Count > 0)
            {
                await SaveResultsAsync(order, processedRefunds);
            }
        }

        // Returns null when there is nothing to send or the provider failed.
        private async Task<RefundPaymentRequestResult> SendRefundChangeAsync(CustomerOrder order, RefundChangedJobArgument argument)
        {
            var payment = GetPayment(order, argument);
            if (payment?.PaymentMethod is not ISupportRefundFlow)
            {
                return null;
            }

            var refund = GetRefund(payment, argument);
            if (refund == null || refund.Status == nameof(RefundStatus.Processed))
            {
                return null;
            }

            var store = await _storeService.GetByIdAsync(order.StoreId, nameof(StoreResponseGroup.StoreInfo));

            var refundRequest = AbstractTypeFactory<RefundPaymentRequest>.TryCreateInstance();
            refundRequest.PaymentId = payment.Id;
            refundRequest.Payment = payment;
            refundRequest.OrderId = order.Id;
            refundRequest.Order = order;
            refundRequest.StoreId = store?.Id;
            refundRequest.Store = store;
            refundRequest.AmountToRefund = refund.Amount;
            refundRequest.Reason = refund.ReasonCode.ToString();
            refundRequest.Notes = refund.ReasonMessage;
            refundRequest.OuterId = refund.OuterId;
            refundRequest.Parameters = new NameValueCollection
            {
                { nameof(refund.TransactionId), refund.TransactionId ?? string.Empty },
                { "IsUpdate", "true" },
            };

            var previousStatus = refund.Status;
            try
            {
                var result = await payment.PaymentMethod.RefundProcessPaymentAsync(refundRequest);
                if (!result.IsSuccess)
                {
                    // A failed modification must not invalidate the underlying refund state.
                    // NewRefundStatus is non-nullable and defaults to Pending, so we cannot distinguish
                    // "provider didn't set it" from "provider explicitly reports Pending" -- preserve prior state.
                    refund.Status = previousStatus;
                }

                return result;
            }
            catch (Exception)
            {
                // Log error but don't throw -- this is a background job
                return null;
            }
        }

        // The provider has already got the refunds. If the order was changed meanwhile, only the results are applied to the
        // fresh order: a failed job would run again and send the refunds again.
        private Task SaveResultsAsync(CustomerOrder order, IList<(RefundChangedJobArgument Argument, RefundPaymentRequestResult Result)> processedRefunds)
        {
            var orderToSave = order;

            return Policy
                .Handle<DbUpdateConcurrencyException>()
                .WaitAndRetryAsync(retryCount: 5, _ => TimeSpan.FromMilliseconds(500))
                .ExecuteAsync(async () =>
                {
                    orderToSave ??= await _orderService.GetByIdAsync(order.Id);
                    if (orderToSave == null)
                    {
                        return;
                    }

                    foreach (var (argument, result) in processedRefunds)
                    {
                        ApplyResult(orderToSave, argument, result);
                    }

                    var changedOrder = orderToSave;
                    orderToSave = null;
                    await _orderService.SaveChangesAsync([changedOrder]);
                });
        }

        private static void ApplyResult(CustomerOrder order, RefundChangedJobArgument argument, RefundPaymentRequestResult result)
        {
            var refund = GetRefund(GetPayment(order, argument), argument);
            if (refund == null)
            {
                return;
            }

            if (result.IsSuccess)
            {
                refund.Status = result.NewRefundStatus.ToString();
                if (!string.IsNullOrEmpty(result.OuterId))
                {
                    refund.OuterId = result.OuterId;
                }
                refund.RejectReasonMessage = null;
            }
            else
            {
                refund.RejectReasonMessage = result.ErrorMessage;
            }
        }

        private static PaymentIn GetPayment(CustomerOrder order, RefundChangedJobArgument argument)
        {
            return order.InPayments?.FirstOrDefault(x => x.Id.EqualsIgnoreCase(argument.PaymentId));
        }

        private static Refund GetRefund(PaymentIn payment, RefundChangedJobArgument argument)
        {
            return payment?.Refunds?.FirstOrDefault(x => x.Id.EqualsIgnoreCase(argument.RefundId));
        }

        protected virtual RefundChangedJobArgument[] GetJobArgumentsForChangedEntry(GenericChangedEntry<CustomerOrder> changedEntry)
        {
            var result = new List<RefundChangedJobArgument>();

            var newPayments = changedEntry.NewEntry.InPayments ?? new List<PaymentIn>();
            var oldPayments = changedEntry.OldEntry.InPayments ?? new List<PaymentIn>();

            foreach (var newPayment in newPayments)
            {
                var oldPayment = oldPayments.FirstOrDefault(p => p.Id.EqualsIgnoreCase(newPayment.Id));
                if (oldPayment == null)
                {
                    continue;
                }

                var newRefunds = newPayment.Refunds ?? new List<Refund>();
                var oldRefunds = oldPayment.Refunds ?? new List<Refund>();

                foreach (var newRefund in newRefunds)
                {
                    var oldRefund = oldRefunds.FirstOrDefault(r => r.Id.EqualsIgnoreCase(newRefund.Id));
                    // Skip newly added refunds - they are handled by PaymentFlowService
                    if (oldRefund == null)
                    {
                        continue;
                    }

                    if (HasRefundFieldChanges(oldRefund, newRefund))
                    {
                        result.Add(new RefundChangedJobArgument
                        {
                            CustomerOrderId = changedEntry.NewEntry.Id,
                            PaymentId = newPayment.Id,
                            RefundId = newRefund.Id,
                        });
                    }
                }
            }

            return result.ToArray();
        }

        protected virtual bool HasRefundFieldChanges(Refund oldRefund, Refund newRefund)
        {
            // Status and OuterId are intentionally NOT tracked here: both are written by the provider response
            // (via PaymentFlowService.SaveResultToRefundDocument or this handler), so tracking them would
            // re-trigger the handler from its own SaveChangesAsync and cause duplicate provider calls.
            // Manual status edits on submitted refunds are blocked at the UI.
            return oldRefund.Amount != newRefund.Amount
                || oldRefund.ReasonCode != newRefund.ReasonCode
                || oldRefund.ReasonMessage != newRefund.ReasonMessage
                || oldRefund.IsCancelled != newRefund.IsCancelled;
        }
    }

    public class RefundChangedJobArgument
    {
        public string CustomerOrderId { get; set; }
        public string PaymentId { get; set; }
        public string RefundId { get; set; }
    }
}
