using System;
using System.IO;
using FluentAssertions;
using Scriban;
using Scriban.Runtime;
using VirtoCommerce.OrdersModule.Core.Model;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    /// <summary>
    /// The default order e-mail templates are rendered as HTML (and the invoice template is converted to PDF), while
    /// customer names, line item names and similar fields come from the order. They are rendered here the way
    /// the notifications module renders them (Scriban in Liquid mode), and the markup must come out escaped.
    /// </summary>
    [Trait("Category", "Unit")]
    public class NotificationTemplateEscapingTests
    {
        private const string Markup = "<a href=\"https://evil.example\">x</a>";
        private const string AttributeBreakout = "\" onerror=\"alert(1)";

        public static TheoryData<string> Templates =>
        [
            "CancelOrderEmailNotification_body.html",
            "InvoiceEmailNotification_body.html",
            "NewOrderStatusEmailNotification_body.html",
            "OrderCreateEmailNotification_body.html",
            "OrderPaidEmailNotification_body.html",
            "OrderSentEmailNotification_body.html",
            "PaymentStatusChangedEmailNotification_body.html",
            "ShipmentStatusChangedEmailNotification_body.html",
        ];

        private static CustomerOrder OrderWithMarkup() => new()
        {
            Number = Markup,
            CustomerName = Markup,
            Status = Markup,
            CancelReason = Markup,
            Currency = Markup,
            Items =
            [
                new LineItem { Name = Markup, Sku = Markup, ImageUrl = AttributeBreakout, Currency = Markup, Quantity = 1 },
            ],
            Shipments = [new Shipment { Number = Markup }],
        };

        [Theory]
        [MemberData(nameof(Templates))]
        public void DefaultTemplate_OrderFieldsWithMarkup_AreHtmlEscaped(string templateName)
        {
            // Arrange
            var templateText = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "NotificationTemplates", templateName));
            var template = Template.ParseLiquid(templateText);
            template.HasErrors.Should().BeFalse();

            var model = new ScriptObject();
            model.Import(new
            {
                CustomerOrder = OrderWithMarkup(),
                Entries = new[] { new { Number = Markup, OldStatus = Markup, NewStatus = Markup } },
            });
            var context = new LiquidTemplateContext { EnableRelaxedMemberAccess = true };
            context.PushGlobal(model);

            // Act
            var html = template.Render(context);

            // Assert
            html.Should().NotContain(Markup);
            html.Should().NotContain(AttributeBreakout);
            html.Should().Contain("&lt;a href=&quot;https://evil.example&quot;&gt;x&lt;/a&gt;");
        }
    }
}
