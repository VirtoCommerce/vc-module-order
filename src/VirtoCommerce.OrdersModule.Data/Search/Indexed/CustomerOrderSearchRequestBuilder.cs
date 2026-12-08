using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using VirtoCommerce.OrdersModule.Core;
using VirtoCommerce.OrdersModule.Core.Model.Search;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.SearchModule.Core.Extensions;
using VirtoCommerce.SearchModule.Core.Model;
using VirtoCommerce.SearchModule.Core.Services;

namespace VirtoCommerce.OrdersModule.Data.Search.Indexed
{
    public class CustomerOrderSearchRequestBuilder : ISearchRequestBuilder
    {
        public string DocumentType { get; } = ModuleConstants.OrderIndexDocumentType;

        /// <summary>
        /// Indexed fields that the authorization handler uses to restrict a scoped user's search.
        /// The multi-select facet logic must never drop them from an aggregation filter.
        /// </summary>
        private static readonly HashSet<string> _scopeFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "storeid", "employeeid" };

        /// <summary>
        /// Indexed money fields. They are left out of filters, aggregations and sorting
        /// when the caller may not see prices (<see cref="CustomerOrderIndexedSearchCriteria.WithPrices"/> is false).
        /// </summary>
        private static readonly HashSet<string> _priceFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "total", "subtotal", "taxtotal", "discounttotal" };

        private readonly ISearchPhraseParser _searchPhraseParser;

        public CustomerOrderSearchRequestBuilder(ISearchPhraseParser searchPhraseParser)
        {
            _searchPhraseParser = searchPhraseParser;
        }

        public Task<SearchRequest> BuildRequestAsync(SearchCriteriaBase criteria)
        {
            // GetFilters() modifies Keyword
            criteria = criteria.CloneTyped();
            var filters = GetFilters(criteria);
            var aggregations = GetAggregations(criteria);
            var sorting = GetSorting(criteria);

            if (criteria is CustomerOrderIndexedSearchCriteria { WithPrices: false })
            {
                filters = filters.Where(x => !ReferencesPriceField(x)).ToList();
                aggregations = aggregations.Where(x => !IsPriceField(x.FieldName)).ToList();
                sorting = sorting.Where(x => !IsPriceField(x.FieldName)).ToList();
            }

            var filter = filters.And();
            aggregations = ApplyMultiSelectFacetSearch(aggregations, filter);

            var request = new SearchRequest
            {
                SearchKeywords = criteria.Keyword,
                SearchFields = new[] { IndexDocumentExtensions.ContentFieldName },
                Filter = filter,
                Aggregations = aggregations,
                Sorting = sorting,
                Skip = criteria.Skip,
                Take = criteria.Take,
            };

            return Task.FromResult(request);
        }

        private List<AggregationRequest> GetAggregations(SearchCriteriaBase criteria)
        {
            var result = new List<AggregationRequest>();

            if (criteria is not CustomerOrderIndexedSearchCriteria indexedSearchCriteria || string.IsNullOrEmpty(indexedSearchCriteria.Facet))
            {
                return result;
            }

            var parseResult = _searchPhraseParser.Parse(indexedSearchCriteria.Facet);
            if (!string.IsNullOrEmpty(parseResult.Keyword))
            {
                var termFacetExpressions = parseResult.Keyword.Split(" ");
                parseResult.Filters.AddRange(termFacetExpressions.Select(x => new TermFilter
                {
                    FieldName = x,
                    Values = new List<string>()
                }));
            }

            result = parseResult.Filters
                .Select<IFilter, AggregationRequest>(filter =>
                {
                    return filter switch
                    {
                        RangeFilter rangeFilter => new RangeAggregationRequest
                        {
                            Id = filter.Stringify(true),
                            FieldName = rangeFilter.FieldName,
                            Values = rangeFilter.Values.Select(x => new RangeAggregationRequestValue
                            {
                                Id = x.Stringify(),
                                Lower = x.Lower,
                                Upper = x.Upper,
                                IncludeLower = x.IncludeLower,
                                IncludeUpper = x.IncludeUpper
                            }).ToList()
                        },
                        TermFilter termFilter => new TermAggregationRequest
                        {
                            FieldName = termFilter.FieldName,
                            Id = filter.Stringify(),
                            Size = 0
                        },
                        _ => null,
                    };
                })
                .Where(x => x != null)
                .ToList();

            return result;
        }

        protected virtual IList<IFilter> GetFilters(SearchCriteriaBase criteria)
        {
            var result = new List<IFilter>();

            if (criteria.ObjectIds?.Any() == true)
            {
                result.Add(new IdsFilter { Values = criteria.ObjectIds });
            }

            if (!string.IsNullOrEmpty(criteria.Keyword))
            {
                var parseResult = _searchPhraseParser.Parse(criteria.Keyword);
                criteria.Keyword = parseResult.Keyword;
                result.AddRange(parseResult.Filters);
            }

            if (criteria is CustomerOrderSearchCriteria orderSearchCriteria)
            {
                result.AddRange(GetPermanentFilters(orderSearchCriteria));
            }

            return result;
        }

        protected virtual IList<IFilter> GetPermanentFilters(CustomerOrderSearchCriteria criteria)
        {
            var result = new List<IFilter>();

            if (!criteria.OuterIds.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("outerid", criteria.OuterIds));
            }

            if (!criteria.StoreIds.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("storeid", criteria.StoreIds));
            }

            if (!criteria.Statuses.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("status", criteria.Statuses));
            }

            if (criteria.StartDate.HasValue && criteria.EndDate.HasValue)
            {
                result.Add(FilterHelper.CreateDateRangeFilter("createddate", criteria.StartDate, criteria.EndDate, true, true));
            }
            else if (criteria.StartDate.HasValue)
            {
                result.Add(FilterHelper.CreateDateRangeFilter("createddate", criteria.StartDate, null, true, true));
            }
            else if (criteria.EndDate.HasValue)
            {
                result.Add(FilterHelper.CreateDateRangeFilter("createddate", null, criteria.EndDate, true, true));
            }

            if (!criteria.CustomerIds.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("customerid", criteria.CustomerIds));
            }

            if (!criteria.OrganizationIds.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("organizationid", criteria.OrganizationIds));
            }

            if (!string.IsNullOrEmpty(criteria.EmployeeId))
            {
                result.Add(FilterHelper.CreateTermFilter("employeeid", criteria.EmployeeId));
            }

            if (!criteria.WithPrototypes)
            {
                result.Add(FilterHelper.CreateTermFilter("isprototype", "false"));
            }

            if (!criteria.PromotionIds.IsNullOrEmpty())
            {
                result.Add(FilterHelper.CreateTermFilter("promotionid", criteria.PromotionIds));
            }

            return result;
        }


        protected virtual IList<SortingField> GetSorting(SearchCriteriaBase criteria)
        {
            var result = new List<SortingField>();

            foreach (var sortInfo in criteria.SortInfos)
            {
                var fieldName = sortInfo.SortColumn.ToLowerInvariant();
                var isDescending = sortInfo.SortDirection == SortDirection.Descending;
                result.Add(new SortingField(fieldName, isDescending));
            }

            return result;
        }

        protected virtual bool IsPriceField(string fieldName)
        {
            return !string.IsNullOrEmpty(fieldName) && _priceFieldNames.Contains(fieldName);
        }

        protected virtual bool ReferencesPriceField(IFilter filter)
        {
            return filter switch
            {
                AndFilter andFilter => andFilter.ChildFilters?.Any(ReferencesPriceField) == true,
                OrFilter orFilter => orFilter.ChildFilters?.Any(ReferencesPriceField) == true,
                NotFilter notFilter => notFilter.ChildFilter != null && ReferencesPriceField(notFilter.ChildFilter),
                INamedFilter => IsPriceField(filter.GetFieldName()),
                _ => false,
            };
        }

        public static List<AggregationRequest> ApplyMultiSelectFacetSearch(List<AggregationRequest> aggregations, IFilter filter)
        {
            foreach (var aggregation in aggregations)
            {
                var aggregationFilterFieldName = aggregation.FieldName ?? (aggregation.Filter as INamedFilter)?.FieldName;

                var andFilter = CloneAsAndFilter(filter);

                // For multi-select facet mechanism, we should select
                // search request filters which do not have the same
                // names such as aggregation filter
                andFilter.ChildFilters = andFilter.ChildFilters
                    .Where(x => KeepInAggregationFilter(x, aggregationFilterFieldName))
                    .ToList();

                aggregation.Filter = aggregation.Filter == null ? andFilter : aggregation.Filter.And(andFilter);
            }

            return aggregations;
        }

        private static AndFilter CloneAsAndFilter(IFilter filter)
        {
            var clonedFilter = filter?.Clone() as IFilter;

            return clonedFilter as AndFilter ?? new AndFilter
            {
                ChildFilters = clonedFilter == null ? new List<IFilter>() : new List<IFilter> { clonedFilter },
            };
        }

        private static bool KeepInAggregationFilter(IFilter filter, string aggregationFilterFieldName)
        {
            if (filter is not INamedFilter namedFilter)
            {
                return true;
            }

            // The scope filters added by the authorization handler are always kept,
            // otherwise a facet on the scope field would count documents outside the caller's scope
            if (_scopeFieldNames.Contains(namedFilter.FieldName))
            {
                return true;
            }

            return !(aggregationFilterFieldName?.StartsWith(namedFilter.FieldName, true, CultureInfo.InvariantCulture) ?? false);
        }
    }
}
