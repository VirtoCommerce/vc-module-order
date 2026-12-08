using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentValidation;
using FluentValidation.Results;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.PaymentModule.Model.Requests;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.StoreModule.Core.Model;
using VirtoCommerce.StoreModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Data.Services;

public class CustomerOrderPaymentService(
    IStoreService storeService,
    ICustomerOrderService customerOrderService,
    ICustomerOrderSearchService customerOrderSearchService,
    IValidator<CustomerOrder> customerOrderValidator)
    : ICustomerOrderPaymentService
{
    public virtual async Task<PostProcessPaymentRequestResult> PostProcessPaymentAsync(PaymentParameters paymentParameters)
    {
        ArgumentNullException.ThrowIfNull(paymentParameters);

        var customerOrder = await GetCustomerOrder(paymentParameters);
        if (customerOrder == null)
        {
            throw new InvalidOperationException($"Cannot find order with ID {paymentParameters.OrderId}");
        }

        var store = await storeService.GetByIdAsync(customerOrder.StoreId, nameof(StoreResponseGroup.StoreInfo));
        if (store == null)
        {
            throw new InvalidOperationException($"Cannot find store with ID {customerOrder.StoreId}");
        }

        var inPayments = GetInPayments(customerOrder, paymentParameters);

        foreach (var inPayment in inPayments)
        {
            // Each payment method must check that these parameters are addressed to it
            var paymentMethodValidationResult = await inPayment.PaymentMethod.ValidatePostProcessRequestAsync(paymentParameters.Parameters);
            if (!paymentMethodValidationResult.IsSuccess)
            {
                continue;
            }

            var paymentMethodRequest = new PostProcessPaymentRequest
            {
                OrderId = customerOrder.Id,
                Order = customerOrder,
                PaymentId = inPayment.Id,
                Payment = inPayment,
                StoreId = customerOrder.StoreId,
                Store = store,
                OuterId = paymentMethodValidationResult.OuterId,
                Parameters = paymentParameters.Parameters,
            };

            var paymentMethodPostProcessResult = await inPayment.PaymentMethod.PostProcessPaymentAsync(paymentMethodRequest);
            if (paymentMethodPostProcessResult == null)
            {
                continue;
            }

            var customerOrderValidationResult = await ValidateAsync(customerOrder);
            if (!customerOrderValidationResult.IsValid)
            {
                return new PostProcessPaymentRequestNotValidResult
                {
                    Errors = customerOrderValidationResult.Errors,
                    ErrorMessage = string.Join(" ", customerOrderValidationResult.Errors.Select(x => x.ErrorMessage)),
                };
            }

            await customerOrderService.SaveChangesAsync([customerOrder]);

            // Order number is required
            paymentMethodPostProcessResult.OrderId = customerOrder.Number;

            return paymentMethodPostProcessResult;
        }

        return new PostProcessPaymentRequestResult { ErrorMessage = "Payment method not found" };
    }

    protected virtual async Task<CustomerOrder> GetCustomerOrder(PaymentParameters paymentParameters)
    {
        if (string.IsNullOrEmpty(paymentParameters.OrderId))
        {
            throw new InvalidOperationException("The 'orderid' parameter must be passed");
        }

        // The id is unique, so look the order up by id first
        var order = await customerOrderService.GetByIdAsync(paymentParameters.OrderId, nameof(CustomerOrderResponseGroup.Full));
        if (order != null)
        {
            return order;
        }

        // Some payment methods require the order number to be passed and returned. Numbers are not unique
        // across stores, so the callback must not be applied when the number matches more than one order.
        var searchCriteria = AbstractTypeFactory<CustomerOrderSearchCriteria>.TryCreateInstance();
        searchCriteria.Number = paymentParameters.OrderId;
        searchCriteria.ResponseGroup = nameof(CustomerOrderResponseGroup.Full);
        searchCriteria.Take = 1;

        var orders = await customerOrderSearchService.SearchAsync(searchCriteria);
        if (orders.TotalCount > 1)
        {
            throw new InvalidOperationException($"More than one order has the number {paymentParameters.OrderId}");
        }

        return orders.Results.FirstOrDefault();
    }

    protected virtual IList<PaymentIn> GetInPayments(CustomerOrder customerOrder, PaymentParameters paymentParameters)
    {
        // Need to use concrete  payment method if its code has been passed, otherwise use all order payment methods
        return customerOrder.InPayments
            .Where(x => x.PaymentMethod != null && (string.IsNullOrEmpty(paymentParameters.PaymentMethodCode) || x.GatewayCode.EqualsIgnoreCase(paymentParameters.PaymentMethodCode)))
            .ToList();
    }

    protected virtual Task<ValidationResult> ValidateAsync(CustomerOrder customerOrder)
    {
        return customerOrderValidator.ValidateAsync(customerOrder);
    }
}
