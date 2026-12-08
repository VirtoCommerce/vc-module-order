namespace VirtoCommerce.OrdersModule.Core.Model.Search
{
    public class CustomerOrderIndexedSearchCriteria : CustomerOrderSearchCriteria
    {
        public string Facet { get; set; }

        /// <summary>
        /// When false, filters, facets and sorting on indexed price fields are ignored.
        /// The data protection service sets it to false for callers who may not read prices.
        /// </summary>
        public bool WithPrices { get; set; } = true;
    }
}
