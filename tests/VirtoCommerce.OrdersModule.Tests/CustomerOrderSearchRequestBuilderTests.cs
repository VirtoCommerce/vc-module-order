using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using VirtoCommerce.OrdersModule.Core.Model;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.OrdersModule.Core.Search.Indexed;
using VirtoCommerce.OrdersModule.Core.Services;
using VirtoCommerce.OrdersModule.Data.Search.Indexed;
using VirtoCommerce.OrdersModule.Data.Services;
using VirtoCommerce.SearchModule.Core.Model;
using VirtoCommerce.SearchModule.Core.Services;
using Xunit;

namespace VirtoCommerce.OrdersModule.Tests
{
    [Trait("Category", "Unit")]
    public class CustomerOrderSearchRequestBuilderTests
    {
        private static TermFilter StoreFilter() => new() { FieldName = "storeid", Values = ["store-a"] };

        private static List<IFilter> GetAggregationFilters(AggregationRequest aggregation)
        {
            return aggregation.Filter.Should().BeOfType<AndFilter>().Subject.ChildFilters.ToList();
        }

        // ORDER-09

        [Fact]
        public void ApplyMultiSelectFacetSearch_SingleFilter_KeepsItInAggregation()
        {
            var aggregations = new List<AggregationRequest> { new TermAggregationRequest { FieldName = "customername" } };

            CustomerOrderSearchRequestBuilder.ApplyMultiSelectFacetSearch(aggregations, StoreFilter());

            GetAggregationFilters(aggregations[0]).Should().ContainSingle()
                .Which.Should().BeOfType<TermFilter>().Which.FieldName.Should().Be("storeid");
        }

        // ORDER-10

        [Theory]
        [InlineData("storeid")]
        [InlineData("employeeid")]
        public void ApplyMultiSelectFacetSearch_FacetOnScopeField_KeepsScopeFilter(string scopeField)
        {
            var scopeFilter = new TermFilter { FieldName = scopeField, Values = ["scope-value"] };
            var statusFilter = new TermFilter { FieldName = "status", Values = ["New"] };
            var filter = new AndFilter { ChildFilters = [scopeFilter, statusFilter] };
            var aggregations = new List<AggregationRequest>
            {
                new TermAggregationRequest { FieldName = scopeField },
                new TermAggregationRequest { FieldName = "status" },
            };

            CustomerOrderSearchRequestBuilder.ApplyMultiSelectFacetSearch(aggregations, filter);

            GetAggregationFilters(aggregations[0]).OfType<TermFilter>().Select(x => x.FieldName).Should().Equal(scopeField, "status");
            // The multi-select behavior is kept for other fields
            GetAggregationFilters(aggregations[1]).OfType<TermFilter>().Select(x => x.FieldName).Should().Equal(scopeField);
        }

        // ORDER-11

        private static CustomerOrderSearchRequestBuilder CreateBuilder()
        {
            var parser = new Mock<ISearchPhraseParser>();
            parser
                .Setup(x => x.Parse(It.IsAny<string>()))
                .Returns((string phrase) => phrase switch
                {
                    "keyword" => new SearchPhraseParseResult
                    {
                        Keyword = "CO-1",
                        Filters =
                        [
                            new RangeFilter { FieldName = "total", Values = [new RangeFilterValue { Lower = "0", Upper = "500" }] },
                            new NotFilter { ChildFilter = new TermFilter { FieldName = "subtotal", Values = ["10"] } },
                            new TermFilter { FieldName = "status", Values = ["New"] },
                        ],
                    },
                    _ => new SearchPhraseParseResult { Keyword = "total status" , Filters = [] },
                });

            return new CustomerOrderSearchRequestBuilder(parser.Object);
        }

        private static CustomerOrderIndexedSearchCriteria Criteria(bool withPrices) => new()
        {
            Keyword = "keyword",
            Facet = "facet",
            Sort = "total:desc;number",
            StoreIds = ["store-a"],
            WithPrices = withPrices,
        };

        private static IEnumerable<string> GetFieldNames(IFilter filter)
        {
            return filter switch
            {
                AndFilter andFilter => andFilter.ChildFilters.SelectMany(GetFieldNames),
                NotFilter notFilter => GetFieldNames(notFilter.ChildFilter),
                INamedFilter namedFilter => [namedFilter.FieldName],
                _ => [],
            };
        }

        [Fact]
        public async Task BuildRequest_WithoutPrices_IgnoresPriceFiltersFacetsAndSorting()
        {
            var request = await CreateBuilder().BuildRequestAsync(Criteria(withPrices: false));

            GetFieldNames(request.Filter).Should().NotContain(["total", "subtotal"]).And.Contain(["status", "storeid"]);
            request.Aggregations.Select(x => x.FieldName).Should().Equal("status");
            request.Sorting.Select(x => x.FieldName).Should().Equal("number");
        }

        [Fact]
        public async Task BuildRequest_WithPrices_KeepsPriceFiltersFacetsAndSorting()
        {
            var request = await CreateBuilder().BuildRequestAsync(Criteria(withPrices: true));

            GetFieldNames(request.Filter).Should().Contain(["total", "subtotal"]);
            request.Aggregations.Select(x => x.FieldName).Should().Contain("total");
            request.Sorting.Select(x => x.FieldName).Should().Contain("total");
        }

        private sealed class TestableDataProtectionService(IIndexedCustomerOrderSearchService indexedSearchService, bool canReadPrices)
            : CustomerOrderDataProtectionService(Mock.Of<ICustomerOrderService>(), null, indexedSearchService, null, null)
        {
            protected override Task<ClaimsPrincipal> GetCurrentUser() => Task.FromResult(new ClaimsPrincipal());

            protected override Task<bool> CanSearchByPrices(ClaimsPrincipal user) => Task.FromResult(canReadPrices);

            protected override Task<bool> CanReadPrices(ClaimsPrincipal user, CustomerOrder order) => Task.FromResult(canReadPrices);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public async Task DataProtectionSearch_PassesPriceVisibilityToIndexedSearch(bool canReadPrices, bool expectedWithPrices)
        {
            var indexedSearchService = new Mock<IIndexedCustomerOrderSearchService>();
            indexedSearchService
                .Setup(x => x.SearchCustomerOrdersAsync(It.IsAny<CustomerOrderIndexedSearchCriteria>()))
                .ReturnsAsync(new CustomerOrderIndexedSearchResult { Results = [] });
            var service = new TestableDataProtectionService(indexedSearchService.Object, canReadPrices);

            await service.SearchCustomerOrdersAsync(new CustomerOrderIndexedSearchCriteria { Sort = "total" });

            indexedSearchService.Verify(x => x.SearchCustomerOrdersAsync(It.Is<CustomerOrderIndexedSearchCriteria>(c => c.WithPrices == expectedWithPrices)), Times.Once);
        }
    }
}
