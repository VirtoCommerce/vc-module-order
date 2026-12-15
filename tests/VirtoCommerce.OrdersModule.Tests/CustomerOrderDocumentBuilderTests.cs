using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using VirtoCommerce.InventoryModule.Core.Services;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Search.Indexed;
using VirtoCommerce.Platform.Core.DynamicProperties;
using VirtoCommerce.SearchModule.Core.Extensions;
using VirtoCommerce.SearchModule.Core.Model;
using VirtoCommerce.StoreModule.Core.Services;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests;

[Trait("Category", "Unit")]
public class CustomerOrderDocumentBuilderTests
{
    [Fact]
    public async Task GetDocumentsAsync_LineItems_NameAndSkuAreSearchableContent()
    {
        var order = new CustomerOrder
        {
            Id = "order-1",
            StoreName = "Store",
            Items =
            [
                new LineItem { Name = "Cola Zero crate", Sku = "COLA-24", Comment = "Leave at the door" },
                new LineItem { Name = "Pepsi can", Sku = "PEP-330" },
            ],
        };

        var document = (await GetBuilder(order).GetDocumentsAsync(["order-1"])).Single();

        GetContent(document).Should().Contain(["Cola Zero crate", "COLA-24", "Leave at the door", "Pepsi can", "PEP-330"]);
    }

    [Fact]
    public async Task GetDocumentsAsync_LineItemWithoutNameAndSku_IsIndexed()
    {
        var order = new CustomerOrder
        {
            Id = "order-1",
            Number = "CO-1",
            StoreName = "Store",
            Items = [new LineItem()],
        };

        var document = (await GetBuilder(order).GetDocumentsAsync(["order-1"])).Single();

        GetContent(document).Should().Contain("CO-1").And.NotContainNulls();
    }

    private static List<object> GetContent(IndexDocument document)
    {
        return document.Fields
            .Where(x => x.Name == IndexDocumentExtensions.ContentFieldName)
            .SelectMany(x => x.Values)
            .ToList();
    }

    private static CustomerOrderDocumentBuilder GetBuilder(CustomerOrder order)
    {
        var customerOrderService = new Mock<ICustomerOrderService>();
        customerOrderService
            .Setup(x => x.GetAsync(It.IsAny<IList<string>>(), It.IsAny<string>(), It.IsAny<bool>()))
            .ReturnsAsync([order]);

        var dynamicPropertySearchService = new Mock<IDynamicPropertySearchService>();
        dynamicPropertySearchService
            .Setup(x => x.SearchAsync(It.IsAny<DynamicPropertySearchCriteria>(), It.IsAny<bool>()))
            .ReturnsAsync(new DynamicPropertySearchResult { Results = [] });

        return new CustomerOrderDocumentBuilder(
            customerOrderService.Object,
            dynamicPropertySearchService.Object,
            Mock.Of<IStoreService>(),
            Mock.Of<IFulfillmentCenterService>());
    }
}
