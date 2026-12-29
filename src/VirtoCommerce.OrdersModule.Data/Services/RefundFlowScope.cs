using System;
using System.Threading;

namespace VirtoCommerce.OrdersModule.Data.Services
{
    /// <summary>
    /// Marks an order save made by <see cref="PaymentFlowService"/>, which sends the refund to the provider itself. The refund
    /// changes in such a save must not start the job that sends an operator's edit, or the provider gets the refund twice.
    /// </summary>
    internal static class RefundFlowScope
    {
        private static readonly AsyncLocal<bool> _isActive = new();

        public static bool IsActive => _isActive.Value;

        public static IDisposable Begin()
        {
            _isActive.Value = true;
            return new Scope();
        }

        private sealed class Scope : IDisposable
        {
            public void Dispose()
            {
                _isActive.Value = false;
            }
        }
    }
}
