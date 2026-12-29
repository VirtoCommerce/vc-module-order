using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Polly;
using VirtoCommerce.CoreModule.Core.Common;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Validators;
using VirtoCommerce.PaymentModule.Core.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.DistributedLock;
using VirtoCommerce.Platform.Core.Settings;
using VirtoCommerce.StoreModule.Core.Model;
using VirtoCommerce.StoreModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Data.Services
{
    public class PaymentFlowService(
        ICustomerOrderService customerOrderService,
        IPaymentService paymentService,
        IStoreService storeService,
        IValidator<OrderPaymentInfo> validator,
        ITenantUniqueNumberGenerator uniqueNumberGenerator,
        IOptions<PaymentDistributedLockOptions> paymentDistributedLockOptions,
        IDistributedLockService distributedLockService) : IPaymentFlowService
    {
        private readonly PaymentDistributedLockOptions _lockOptions = paymentDistributedLockOptions.Value;

        // The number of the refund or capture document created for each request: the transaction ID can be empty or reused.
        private readonly ConditionalWeakTable<OrderPaymentRequest, string> _documentNumbers = [];

        protected virtual string[] CaptureRuleSets => [PaymentRequestValidator.DefaultRuleSet, PaymentRequestValidator.CaptureRuleSet];
        protected virtual string[] RefundRuleSets => [PaymentRequestValidator.DefaultRuleSet, PaymentRequestValidator.RefundRuleSet];

        protected virtual PaymentStatus[] CaptureAllowedPaymentStatuses => [PaymentStatus.Authorized, PaymentStatus.Paid];
        protected virtual PaymentStatus[] RefundAllowedPaymentStatuses => [PaymentStatus.Paid, PaymentStatus.PartiallyRefunded, PaymentStatus.Refunded];

        public virtual async Task<string> GetLockResourceKeyAsync(OrderPaymentRequest request)
        {
            string partKey = null;

            if (!string.IsNullOrEmpty(request.OrderId))
            {
                partKey = request.OrderId;
            }
            else if (!string.IsNullOrEmpty(request.PaymentId))
            {
                var payment = await paymentService.GetByIdAsync(request.PaymentId);
                partKey = payment?.OrderId;
            }

            return string.IsNullOrEmpty(partKey)
                ? throw new InvalidOperationException("Unable to determine lock resource key: the parameter was not passed or the object was not found.")
                : OrderPaymentLock.GetResourceKey(partKey);
        }

        #region Refund

        public virtual async Task<RefundOrderPaymentResult> RefundPaymentAsync(RefundOrderPaymentRequest request)
        {
            try
            {
                var resourceKey = await GetLockResourceKeyAsync(request);

                if (string.IsNullOrEmpty(resourceKey))
                {
                    throw new InvalidOperationException("Lock resource key is null or empty.");
                }

                var result = await distributedLockService.ExecuteAsync(resourceKey,
                    () => RefundPaymentInternalAsync(request),
                    _lockOptions.LockTimeout,
                    _lockOptions.TryLockTimeout,
                    _lockOptions.RetryInterval);

                return result;
            }
            catch (Exception ex)
            {
                return new RefundOrderPaymentResult
                {
                    Succeeded = false,
                    ErrorCode = PaymentFlowErrorCodes.PaymentFailed,
                    ErrorMessage = ex.Message
                };
            }
        }

        protected virtual async Task<RefundOrderPaymentResult> RefundPaymentInternalAsync(RefundOrderPaymentRequest request)
        {
            var dbConcurrencyRetryPolicy = Policy.Handle<DbUpdateConcurrencyException>().WaitAndRetryAsync(retryCount: 5, _ => TimeSpan.FromMilliseconds(500));
            var result = await dbConcurrencyRetryPolicy.ExecuteAsync(async () => await CreateRefundDocument(request));

            if (!result.Succeeded)
            {
                return result;
            }

            RefundPaymentRequestResult refundResult;
            try
            {
                refundResult = await ProcessRefund(request);
            }
            catch (Exception ex)
            {
                // Save refund as Rejected so the document reflects the failure
                var rejectedResult = new RefundPaymentRequestResult { IsSuccess = false, ErrorMessage = ex.Message };
                try
                {
                    await dbConcurrencyRetryPolicy.ExecuteAsync(async () =>
                        await SaveResultToRefundDocument(request, rejectedResult));
                }
                catch
                {
                    // Best-effort: don't mask the original error
                }

                result.Succeeded = false;
                result.ErrorCode = PaymentFlowErrorCodes.PaymentFailed;
                result.ErrorMessage = ex.Message;

                return result;
            }

            result = await dbConcurrencyRetryPolicy.ExecuteAsync(async () => await SaveResultToRefundDocument(request, refundResult));

            return result;
        }

        protected virtual async Task<RefundOrderPaymentResult> CreateRefundDocument(RefundOrderPaymentRequest request)
        {
            var result = AbstractTypeFactory<RefundOrderPaymentResult>.TryCreateInstance();

            if (request.Amount is null or <= 0)
            {
                result.Succeeded = false;
                result.ErrorCode = PaymentFlowErrorCodes.InvalidRequestError;
                result.ErrorMessage = PaymentErrorDescriber.AmountRequired();
                return result;
            }

            var paymentInfo = await GetPaymentInfoAsync(request, RefundAllowedPaymentStatuses);

            // validate payment
            var validationResult = await validator.ValidateAsync(paymentInfo, options => options.IncludeRuleSets(RefundRuleSets));
            if (!validationResult.IsValid)
            {
                var error = validationResult.Errors.FirstOrDefault();
                result.ErrorMessage = error?.ErrorMessage;
                result.ErrorCode = error?.ErrorCode;

                return result;
            }

            paymentInfo.Payment.Refunds ??= new List<Refund>();

            // Allows to Update and Retry Rejected Refund document.
            var refund = paymentInfo.Payment.Refunds.FirstOrDefault(r => r.TransactionId == request.TransactionId
                && CanReuseDocument(r.Status, r.TransactionId, nameof(RefundStatus.Processed), nameof(RefundStatus.Rejected)));

            if (refund != null)
            {
                UpdateRefund(refund, paymentInfo.Payment, paymentInfo.Store, request);
            }
            else
            {
                refund = CreateRefund(paymentInfo.Payment, paymentInfo.Store, request);
                paymentInfo.Payment.Refunds.Add(refund);
            }

            using (RefundFlowScope.Begin())
            {
                await customerOrderService.SaveChangesAsync([paymentInfo.CustomerOrder]);
            }

            _documentNumbers.AddOrUpdate(request, refund.Number);

            result.Succeeded = true;

            return result;
        }

        protected virtual void UpdateRefund(Refund refund, PaymentIn payment, Store store, RefundOrderPaymentRequest request)
        {
            refund.Amount = request.Amount.Value;
            refund.ReasonCode = EnumUtility.SafeParse(request.ReasonCode, RefundReasonCode.Other);
            refund.ReasonMessage = request.ReasonMessage;
            refund.Comment = request.ReasonMessage;
            refund.OuterId = request.OuterId;
            refund.TransactionId = request.TransactionId;

            refund.Status = nameof(RefundStatus.Pending);
            refund.Currency = payment.Currency;
            refund.CustomerOrderId = payment.OrderId;
            refund.VendorId = payment.VendorId;
        }

        protected virtual Refund CreateRefund(PaymentIn payment, Store store, RefundOrderPaymentRequest request)
        {
            var refund = AbstractTypeFactory<Refund>.TryCreateInstance();

            var numberTemplate = store.Settings.GetValue<string>(Core.ModuleConstants.Settings.General.RefundNewNumberTemplate);
            refund.Number = uniqueNumberGenerator.GenerateNumber(store.Id, numberTemplate);

            refund.Amount = request.Amount.Value;
            refund.ReasonCode = EnumUtility.SafeParse(request.ReasonCode, RefundReasonCode.Other);
            refund.ReasonMessage = request.ReasonMessage;
            refund.Comment = request.ReasonMessage;
            refund.OuterId = request.OuterId;
            refund.TransactionId = request.TransactionId;

            refund.Status = nameof(RefundStatus.Pending);
            refund.Currency = payment.Currency;
            refund.CustomerOrderId = payment.OrderId;
            refund.VendorId = payment.VendorId;

            return refund;
        }

        protected virtual async Task<RefundPaymentRequestResult> ProcessRefund(RefundOrderPaymentRequest request)
        {
            var paymentInfo = await GetPaymentInfoAsync(request, RefundAllowedPaymentStatuses);
            var refundRequest = GetRefundPaymentRequest(paymentInfo, request);

            return await paymentInfo.Payment.PaymentMethod.RefundProcessPaymentAsync(refundRequest);
        }

        protected virtual RefundPaymentRequest GetRefundPaymentRequest(OrderPaymentInfo paymentInfo, RefundOrderPaymentRequest request)
        {
            var result = AbstractTypeFactory<RefundPaymentRequest>.TryCreateInstance();

            FillPaymentRequestBase(paymentInfo, result);

            result.AmountToRefund = request.Amount.Value;
            result.Reason = request.ReasonCode;
            result.Notes = request.ReasonMessage;
            result.OuterId = request.OuterId;

            result.Parameters ??= [];

            result.Parameters.Add(nameof(request.TransactionId), request.TransactionId ?? string.Empty);

            return result;
        }

        protected virtual async Task<RefundOrderPaymentResult> SaveResultToRefundDocument(RefundOrderPaymentRequest request, RefundPaymentRequestResult refundResult)
        {
            var result = AbstractTypeFactory<RefundOrderPaymentResult>.TryCreateInstance();

            var paymentInfo = await GetPaymentInfoAsync(request, RefundAllowedPaymentStatuses);
            var refund = GetDocument(request, paymentInfo.Payment.Refunds.Where(x => x.TransactionId == request.TransactionId), nameof(RefundStatus.Pending));

            if (refundResult.IsSuccess)
            {
                refund.Status = refundResult.NewRefundStatus.ToString();
                if (!string.IsNullOrEmpty(refundResult.OuterId))
                {
                    refund.OuterId = refundResult.OuterId;
                }
                result.RefundStatus = refund.Status;
                result.Succeeded = true;
            }
            else
            {
                refund.Status = nameof(RefundStatus.Rejected);
                result.ErrorCode = PaymentFlowErrorCodes.PaymentFailed;
                result.ErrorMessage = refundResult.ErrorMessage;
            }

            await customerOrderService.SaveChangesAsync([paymentInfo.CustomerOrder]);

            return result;
        }

        #endregion

        #region Capture

        public virtual async Task<CaptureOrderPaymentResult> CapturePaymentAsync(CaptureOrderPaymentRequest request)
        {
            try
            {
                var resourceKey = await GetLockResourceKeyAsync(request);

                if (string.IsNullOrEmpty(resourceKey))
                {
                    throw new InvalidOperationException("Lock resource key is null or empty.");
                }

                var result = await distributedLockService.ExecuteAsync(resourceKey,
                    () => CapturePaymentInternalAsync(request),
                    _lockOptions.LockTimeout,
                    _lockOptions.TryLockTimeout,
                    _lockOptions.RetryInterval);

                return result;
            }
            catch (Exception ex)
            {
                return new CaptureOrderPaymentResult
                {
                    Succeeded = false,
                    ErrorCode = PaymentFlowErrorCodes.PaymentFailed,
                    ErrorMessage = ex.Message
                };
            }
        }

        // Validate, add new capture request, save to DB
        public virtual async Task<CaptureOrderPaymentResult> CreateCaptureDocument(CaptureOrderPaymentRequest request)
        {
            var result = AbstractTypeFactory<CaptureOrderPaymentResult>.TryCreateInstance();

            if (request.Amount is null or <= 0)
            {
                result.Succeeded = false;
                result.ErrorCode = PaymentFlowErrorCodes.InvalidRequestError;
                result.ErrorMessage = PaymentErrorDescriber.AmountRequired();
                return result;
            }

            // Paid status is also available for capture operation, since in case of multiple captures per single payment we don't know when it will be the last capture
            var paymentInfo = await GetPaymentInfoAsync(request, CaptureAllowedPaymentStatuses);

            // Validate payment
            var validationResult = await validator.ValidateAsync(paymentInfo, options => options.IncludeRuleSets(CaptureRuleSets));
            if (!validationResult.IsValid)
            {
                var error = validationResult.Errors.FirstOrDefault();
                result.ErrorMessage = error?.ErrorMessage;
                result.ErrorCode = error?.ErrorCode;

                return result;
            }

            paymentInfo.Payment.Captures ??= new List<Capture>();

            // Allows to Update and Retry Rejected Capture document.
            var capture = paymentInfo.Payment.Captures.FirstOrDefault(c => c.TransactionId == request.TransactionId
                && CanReuseDocument(c.Status, c.TransactionId, nameof(CaptureStatus.Processed), nameof(CaptureStatus.Rejected)));

            if (capture != null)
            {
                UpdateCapture(capture, paymentInfo.Payment, paymentInfo.Store, request);
            }
            else
            {
                capture = CreateCapture(paymentInfo.Payment, paymentInfo.Store, request);
                paymentInfo.Payment.Captures.Add(capture);
            }

            await customerOrderService.SaveChangesAsync([paymentInfo.CustomerOrder]);

            _documentNumbers.AddOrUpdate(request, capture.Number);

            result.Succeeded = true;

            return result;
        }

        public virtual async Task<CaptureOrderPaymentResult> SaveResultToCaptureDocument(CaptureOrderPaymentRequest request, CapturePaymentRequestResult captureResult)
        {
            var result = AbstractTypeFactory<CaptureOrderPaymentResult>.TryCreateInstance();

            var paymentInfo = await GetPaymentInfoAsync(request, CaptureAllowedPaymentStatuses);
            var capture = GetDocument(request, paymentInfo.Payment.Captures.Where(x => x.TransactionId == request.TransactionId), nameof(CaptureStatus.Pending));

            if (captureResult.IsSuccess)
            {
                capture.Status = nameof(CaptureStatus.Processed);
                if (!string.IsNullOrEmpty(captureResult.OuterId))
                {
                    capture.OuterId = captureResult.OuterId;
                }
                paymentInfo.Payment.Status = captureResult.NewPaymentStatus.ToString();
                result.PaymentStatus = paymentInfo.Payment.Status;
                result.Succeeded = true;
            }
            else
            {
                capture.Status = nameof(CaptureStatus.Rejected);
                result.ErrorCode = PaymentFlowErrorCodes.PaymentFailed;
                result.ErrorMessage = captureResult.ErrorMessage;
            }

            await customerOrderService.SaveChangesAsync([paymentInfo.CustomerOrder]);

            return result;
        }

        public virtual async Task<CapturePaymentRequestResult> ProcessCapture(CaptureOrderPaymentRequest request)
        {
            // Paid status is also available for capture operation, since in case of multiple captures per single payment we don't know when it will be the last capture
            var paymentInfo = await GetPaymentInfoAsync(request, CaptureAllowedPaymentStatuses);
            var captureRequest = GetCapturePaymentRequest(paymentInfo, request);

            return await paymentInfo.Payment.PaymentMethod.CaptureProcessPaymentAsync(captureRequest);
        }

        protected virtual async Task<CaptureOrderPaymentResult> CapturePaymentInternalAsync(CaptureOrderPaymentRequest request)
        {
            var dbConcurrencyRetryPolicy = Policy.Handle<DbUpdateConcurrencyException>().WaitAndRetryAsync(retryCount: 5, _ => TimeSpan.FromMilliseconds(500));
            var result = await dbConcurrencyRetryPolicy.ExecuteAsync(async () => await CreateCaptureDocument(request));

            if (!result.Succeeded)
            {
                return result;
            }

            CapturePaymentRequestResult captureResult;
            try
            {
                captureResult = await ProcessCapture(request);
            }
            catch (Exception ex)
            {
                // Save capture as Rejected so the document reflects the failure
                var rejectedResult = new CapturePaymentRequestResult { IsSuccess = false, ErrorMessage = ex.Message };
                try
                {
                    await dbConcurrencyRetryPolicy.ExecuteAsync(async () =>
                        await SaveResultToCaptureDocument(request, rejectedResult));
                }
                catch
                {
                    // Best-effort: don't mask the original error
                }

                result.Succeeded = false;
                result.ErrorCode = PaymentFlowErrorCodes.PaymentFailed;
                result.ErrorMessage = ex.Message;

                return result;
            }

            result = await dbConcurrencyRetryPolicy.ExecuteAsync(async () => await SaveResultToCaptureDocument(request, captureResult));

            return result;
        }

        protected virtual CapturePaymentRequest GetCapturePaymentRequest(OrderPaymentInfo paymentInfo, CaptureOrderPaymentRequest request)
        {
            var result = AbstractTypeFactory<CapturePaymentRequest>.TryCreateInstance();

            FillPaymentRequestBase(paymentInfo, result);

            result.CaptureAmount = request.Amount.Value;
            result.OuterId = request.OuterId;

            result.Parameters ??= [];

            result.Parameters.Add(nameof(request.CloseTransaction), request.CloseTransaction.ToString());
            result.Parameters.Add(nameof(request.CaptureDetails), request.CaptureDetails ?? string.Empty);
            result.Parameters.Add(nameof(request.TransactionId), request.TransactionId ?? string.Empty);

            return result;
        }

        protected virtual Capture CreateCapture(PaymentIn payment, Store store, CaptureOrderPaymentRequest request)
        {
            var capture = AbstractTypeFactory<Capture>.TryCreateInstance();

            var numberTemplate = store.Settings.GetValue<string>(Core.ModuleConstants.Settings.General.CaptureNewNumberTemplate);
            capture.Number = uniqueNumberGenerator.GenerateNumber(store.Id, numberTemplate);

            capture.Amount = request.Amount.Value;
            capture.Comment = request.CaptureDetails;
            capture.OuterId = request.OuterId;
            capture.TransactionId = request.TransactionId;
            capture.CloseTransaction = request.CloseTransaction;

            capture.Status = nameof(CaptureStatus.Pending);
            capture.Currency = payment.Currency;
            capture.CustomerOrderId = payment.OrderId;
            capture.VendorId = payment.VendorId;

            return capture;
        }

        protected virtual void UpdateCapture(Capture capture, PaymentIn payment, Store store, CaptureOrderPaymentRequest request)
        {
            capture.Amount = request.Amount.Value;
            capture.Comment = request.CaptureDetails;
            capture.OuterId = request.OuterId;
            capture.TransactionId = request.TransactionId;
            capture.CloseTransaction = request.CloseTransaction;

            capture.Status = nameof(CaptureStatus.Pending);
            capture.Currency = payment.Currency;
            capture.CustomerOrderId = payment.OrderId;
            capture.VendorId = payment.VendorId;
        }

        #endregion

        protected virtual async Task<OrderPaymentInfo> GetPaymentInfoAsync(OrderPaymentRequest request, params PaymentStatus[] allowedStatuses)
        {
            var result = AbstractTypeFactory<OrderPaymentInfo>.TryCreateInstance();

            if (!string.IsNullOrEmpty(request.OrderId))
            {
                result.CustomerOrder = await customerOrderService.GetByIdAsync(request.OrderId, nameof(CustomerOrderResponseGroup.Full));

                result.Payment = string.IsNullOrEmpty(request.PaymentId)
                    ? result.CustomerOrder?.InPayments?.FirstOrDefault(x => allowedStatuses.Contains(x.PaymentStatus))
                    : result.CustomerOrder?.InPayments?.FirstOrDefault(x => x.Id == request.PaymentId && allowedStatuses.Contains(x.PaymentStatus));
            }
            else if (!string.IsNullOrEmpty(request.PaymentId))
            {
                result.Payment = await paymentService.GetByIdAsync(request.PaymentId);
                result.CustomerOrder = await customerOrderService.GetByIdAsync(result.Payment?.OrderId, nameof(CustomerOrderResponseGroup.Full));

                // take payment from order since Order payment contains instanced PaymentMethod (payment taken from service doesn't)
                result.Payment = result.CustomerOrder?.InPayments?.FirstOrDefault(x => x.Id == request.PaymentId && allowedStatuses.Contains(x.PaymentStatus));
            }

            result.Store = await storeService.GetByIdAsync(result.CustomerOrder?.StoreId, nameof(StoreResponseGroup.StoreInfo));

            return result;
        }

        /// <summary>
        /// A rejected document can be sent again. One still waiting for its result can be too, but only when its transaction ID
        /// says it is the same operation: without the ID it can be another one.
        /// </summary>
        private static bool CanReuseDocument(string status, string transactionId, string processedStatus, string rejectedStatus)
        {
            return status == rejectedStatus || (status != processedStatus && !string.IsNullOrEmpty(transactionId));
        }

        /// <summary>
        /// The document created for the request. When it is not known (the document was created by an overridden method or by
        /// another instance of the service), the latest one still waiting for a result.
        /// </summary>
        private T GetDocument<T>(OrderPaymentRequest request, IEnumerable<T> documents, string pendingStatus)
            where T : OrderOperation
        {
            var candidates = documents.ToList();
            var isKnown = _documentNumbers.TryGetValue(request, out var number) && !string.IsNullOrEmpty(number);

            return (isKnown ? candidates.FirstOrDefault(x => x.Number == number) : null)
                ?? candidates.OrderByDescending(x => x.Status == pendingStatus).ThenByDescending(x => x.CreatedDate).First();
        }

        private static void FillPaymentRequestBase(OrderPaymentInfo paymentInfo, PaymentRequestBase result)
        {
            result.OrderId = paymentInfo.CustomerOrder.Id;
            result.Order = paymentInfo.CustomerOrder;
            result.PaymentId = paymentInfo.Payment.Id;
            result.Payment = paymentInfo.Payment;
            result.StoreId = paymentInfo.Store.Id;
            result.Store = paymentInfo.Store;
        }
    }
}
