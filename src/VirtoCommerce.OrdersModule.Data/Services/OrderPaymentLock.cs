using System;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.Platform.Core.DistributedLock;

namespace VirtoCommerce.OrdersModule.Data.Services
{
    /// <summary>
    /// The lock shared by everything that captures, refunds or voids the payments of an order.
    /// </summary>
    internal static class OrderPaymentLock
    {
        public static string GetResourceKey(string orderId)
        {
            return $"{nameof(CustomerOrder)}:{orderId}";
        }

        public static Task ExecuteAsync(IDistributedLockService lockService, PaymentDistributedLockOptions options, string orderId, Func<Task> action)
        {
            // The obsolete constructors of the event handlers have no lock service: they work as before.
            if (lockService == null)
            {
                return action();
            }

            return lockService.ExecuteAsync(
                GetResourceKey(orderId),
                async () =>
                {
                    await action();
                    return true;
                },
                options.LockTimeout,
                options.TryLockTimeout,
                options.RetryInterval);
        }
    }
}
