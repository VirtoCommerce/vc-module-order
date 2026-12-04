using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Events;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Model;
using VirtoCommerce.OrdersModule.Data.Repositories;
using VirtoCommerce.Platform.Caching;
using VirtoCommerce.Platform.Core.Caching;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Events;
using VirtoCommerce.Platform.Data.GenericCrud;

namespace VirtoCommerce.OrdersModule.Data.Services
{
    public class PaymentService : OuterEntityService<PaymentIn, PaymentInEntity, PaymentChangeEvent, PaymentChangedEvent>, IPaymentService
    {
        private readonly Func<IOrderRepository> _repositoryFactory;
        private readonly ICustomerOrderService _customerOrderService;

        public PaymentService(
            Func<IOrderRepository> repositoryFactory,
            IPlatformMemoryCache platformMemoryCache,
            IEventPublisher eventPublisher,
            ICustomerOrderService customerOrderService)
            : base(repositoryFactory, platformMemoryCache, eventPublisher)
        {
            _repositoryFactory = repositoryFactory;
            _customerOrderService = customerOrderService;
        }

        public override Task SaveChangesAsync(IList<PaymentIn> models)
        {
            ArgumentNullException.ThrowIfNull(models);

            return SaveChangesInternalAsync(models);
        }

        private async Task SaveChangesInternalAsync(IList<PaymentIn> models)
        {
            await EnsurePaymentsStayInTheirOrders(models);

            await DoBulkActionsWithOrderAggregate(models, (order, payment) =>
            {
                order.InPayments.Remove(payment);
                order.InPayments.Add(payment);
            });
        }

        /// <summary>
        /// A stored payment can only be saved into the order it belongs to. Otherwise a caller authorized
        /// for one order could replace a payment of another order by sending its id with a different OrderId.
        /// </summary>
        protected virtual async Task EnsurePaymentsStayInTheirOrders(IList<PaymentIn> payments)
        {
            var paymentIds = payments
                .Where(x => !x.IsTransient() && !string.IsNullOrEmpty(x.OrderId))
                .Select(x => x.Id)
                .Distinct()
                .ToList();

            if (paymentIds.Count == 0)
            {
                return;
            }

            var storedPayments = await GetAsync(paymentIds, responseGroup: null, clone: false);

            foreach (var storedPayment in storedPayments)
            {
                var movedPayment = payments.FirstOrDefault(x => x.Id == storedPayment.Id && !x.OrderId.EqualsIgnoreCase(storedPayment.OrderId));
                if (movedPayment != null)
                {
                    throw new InvalidOperationException($"Payment {movedPayment.Id} belongs to another order and cannot be saved into order {movedPayment.OrderId}.");
                }
            }
        }

        public override async Task DeleteAsync(IList<string> ids, bool softDelete = false)
        {
            if (ids == null)
            {
                throw new ArgumentNullException(nameof(ids));
            }

            using var repository = _repositoryFactory();
            var paymentEntities = await repository.GetPaymentsByIdsAsync(ids);
#pragma warning disable VC0014 // Type or member is obsolete
            var payments = paymentEntities.Select(ToModel).ToArray();
#pragma warning restore VC0014 // Type or member is obsolete

            await DoBulkActionsWithOrderAggregate(payments, (order, payment) =>
            {
                order.InPayments.Remove(payment);
            });
        }

        protected virtual async Task DoBulkActionsWithOrderAggregate(IList<PaymentIn> payments, Action<CustomerOrder, PaymentIn> action)
        {
            if (payments.Any(x => string.IsNullOrEmpty(x.OrderId)))
            {
                throw new OperationCanceledException($"{nameof(PaymentIn.OrderId)} must be set.");
            }
            var orderIds = payments.Select(x => x.OrderId).Distinct().ToArray();
            if (orderIds.Length > 0)
            {
                var ordersAggregates = await _customerOrderService.GetAsync(orderIds);
                foreach (var payment in payments)
                {
                    var orderAggregateRoot = ordersAggregates.FirstOrDefault(x => x.Id == payment.OrderId);
                    if (orderAggregateRoot != null)
                    {
                        action(orderAggregateRoot, payment);
                    }
                }
                await _customerOrderService.SaveChangesAsync(ordersAggregates.ToArray());
            }
            ClearCache(payments);
        }

        protected override Task<IList<PaymentInEntity>> LoadEntities(IRepository repository, IList<string> ids, string responseGroup)
        {
            return ((IOrderRepository)repository).GetPaymentsByIdsAsync(ids);
        }

        protected override IQueryable<PaymentInEntity> GetEntitiesQuery(IRepository repository)
        {
            return ((IOrderRepository)repository).InPayments;
        }

        protected override void ClearCache(IList<PaymentIn> models)
        {
            base.ClearCache(models);

            // Clear order cache
            GenericSearchCachingRegion<CustomerOrder>.ExpireRegion();

            var orderIds = models.Select(x => x.OrderId).Distinct().ToArray();

            foreach (var id in orderIds)
            {
                GenericCachingRegion<CustomerOrder>.ExpireTokenForKey(id);
            }
        }
    }
}
