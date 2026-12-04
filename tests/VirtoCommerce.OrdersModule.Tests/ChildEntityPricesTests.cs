using FluentAssertions;
using VirtoCommerce.OrdersModule.Core.Model;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    /// <summary>
    /// Configuration items of a line item and gateway transactions of a payment carry money too,
    /// so they must be hidden with the prices of their owner and restored before a save.
    /// </summary>
    [Trait("Category", "CI")]
    public class ChildEntityPricesTests
    {
        private static readonly string _withoutPrices = (CustomerOrderResponseGroup.Full & ~CustomerOrderResponseGroup.WithPrices).ToString();

        private static LineItem ConfiguredLineItem() => new()
        {
            Id = "item",
            Price = 100m,
            ConfigurationItems =
            [
                new ConfigurationItem { Id = "part", Quantity = 2, Price = 30m, SalePrice = 25m },
            ],
        };

        private static PaymentIn PaymentWithTransaction() => new()
        {
            Id = "payment",
            Total = 100m,
            Transactions =
            [
                new PaymentGatewayTransaction { Id = "transaction", Amount = 100m, RequestData = "amount=100", ResponseData = "captured=100", Status = "Paid" },
            ],
        };

        [Fact]
        public void LineItemReduceDetails_WithoutPrices_HidesConfigurationItemPrices()
        {
            var item = ConfiguredLineItem();

            item.ReduceDetails(_withoutPrices);

            var part = item.ConfigurationItems.Should().ContainSingle().Subject;
            part.Price.Should().Be(0m);
            part.SalePrice.Should().Be(0m);
            part.ExtendedPrice.Should().Be(0m);
        }

        [Fact]
        public void LineItemRestoreDetails_RestoresConfigurationItemPrices()
        {
            var item = ConfiguredLineItem();
            item.ReduceDetails(_withoutPrices);

            item.RestoreDetails(ConfiguredLineItem());

            var part = item.ConfigurationItems.Should().ContainSingle().Subject;
            part.Price.Should().Be(30m);
            part.SalePrice.Should().Be(25m);
        }

        [Fact]
        public void PaymentReduceDetails_WithoutPrices_HidesTransactionAmountsAndPayloads()
        {
            var payment = PaymentWithTransaction();

            payment.ReduceDetails(_withoutPrices);

            var transaction = payment.Transactions.Should().ContainSingle().Subject;
            transaction.Amount.Should().Be(0m);
            transaction.RequestData.Should().BeNull();
            transaction.ResponseData.Should().BeNull();
            transaction.Status.Should().Be("Paid");
        }

        [Fact]
        public void PaymentRestoreDetails_RestoresTransactionAmountsAndPayloads()
        {
            var payment = PaymentWithTransaction();
            payment.ReduceDetails(_withoutPrices);

            payment.RestoreDetails(PaymentWithTransaction());

            var transaction = payment.Transactions.Should().ContainSingle().Subject;
            transaction.Amount.Should().Be(100m);
            transaction.RequestData.Should().Be("amount=100");
            transaction.ResponseData.Should().Be("captured=100");
        }

        [Fact]
        public void PaymentReduceDetails_WithPrices_KeepsTransactions()
        {
            var payment = PaymentWithTransaction();

            payment.ReduceDetails(CustomerOrderResponseGroup.Full.ToString());

            payment.Transactions.Should().ContainSingle().Which.Amount.Should().Be(100m);
        }
    }
}
