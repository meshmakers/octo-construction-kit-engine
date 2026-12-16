using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;

namespace Meshmakers.Octo.Runtime.Contracts.Repositories.Query;

/// <summary>
///     Represents query options for runtime queries.
/// </summary>
public record RtEntityQueryOptions : FieldFilterCriteria
{
    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="logicalOperator">The logical operator to use for combining field filters</param>
    /// <param name="language">The language to use for text search. This text has to be the two-letter ISO language name.</param>
    private RtEntityQueryOptions(LogicalOperators logicalOperator = LogicalOperators.And, string language = "en")
     : base(logicalOperator)
    {
        Language = language;
    }

    /// <summary>
    ///     The language to use for text search. This text has to be
    ///     the two-letter ISO language name.
    /// </summary>
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    public string Language { get; private set; }

    /// <summary>
    ///     Represents global filter settings for the query.
    /// </summary>
    // ReSharper disable once UnusedAutoPropertyAccessor.Global
    public GlobalRtEntityFilter? GlobalFilter { get; private set; }

    /// <summary>
    ///     Represents full text search function for configured attributes (dependent of data source type)
    /// </summary>
    public TextSearchFilter? TextSearchFilter { get; private set; }

    /// <summary>
    ///     Represents text search function for specific attributes.
    /// </summary>
    public AttributeSearchFilter? AttributeSearchFilter { get; private set; }

    /// <summary>
    ///     Represents aggregation input for grouping by specific attributes.
    /// </summary>
    public FieldAggregationInput? FieldAggregation { get; private set; }

    /// <summary>
    /// Represents aggregation input for the result.
    /// </summary>
    public AggregationInput? ResultAggregation { get; private set; }

    /// <summary>
    ///     Represents sort order for specific attributes.
    /// </summary>
    public ICollection<SortOrderItem>? SortOrders { get; private set; }
    
    /// <summary>
    ///     Represents geospatial filter for specific attributes.
    /// </summary>
    public ICollection<GeospatialFilter>? GeospatialFilters { get; internal set; }

    /// <summary>
    ///     Controls how navigation properties affect the result set.
    ///     Default is <see cref="NavigationFilterMode.Filter"/> which filters out entities without associations.
    /// </summary>
    public NavigationFilterMode NavigationFilterMode { get; private set; } = NavigationFilterMode.Filter;

    /// <summary>
    ///     When set to <c>true</c>, the query result cache is bypassed for this query.
    ///     This is useful for pipeline queries where underlying data may have changed between executions.
    /// </summary>
    public bool DisableCaching { get; private set; }

    /// <summary>
    ///     The attributes the caller reads (AB#8902): <c>null</c> (the default) reads every attribute, as before.
    ///     A list - also an empty one - makes the query return the entities with only these attributes inside
    ///     <c>Attributes</c>, plus the attributes the query itself needs (field filters, attribute search, sort orders,
    ///     geospatial filters, field and result aggregations); every other attribute is not read from the database.
    ///     The system fields (<c>RtId</c>, <c>CkTypeId</c>, <c>RtWellKnownName</c>, <c>RtState</c>, <c>RtVersion</c>,
    ///     the dates, <c>RtCreatedBy</c>, <c>RtDisplayName</c>, <c>RtDisplayDescription</c>) and the associations are
    ///     always returned. Each entry is an attribute name or path; a path (<c>TimeRange.From</c>) selects its root
    ///     attribute as a whole. Entities read with a selection are read models: a replace or insert of one that holds
    ///     only part of its attributes is refused with a <see cref="RuntimeRepositoryException" /> before anything is
    ///     written; a partial update writes only the attributes it holds.
    /// </summary>
    /// <remarks>
    ///     A list (ordered, without duplicates) so that the reflective DataLoader batch key of the asset repository
    ///     renders it; set it with <see cref="SelectAttributes" />.
    /// </remarks>
    public IList<string>? SelectedAttributes { get; private set; }

    /// <summary>
    ///     Creates a new instance of <see cref="RtEntityQueryOptions" />.
    /// </summary>
    /// <param name="logicalOperator">The logical operator to use for combining field filters</param>
    /// <param name="language">The language to use for text search. This text has to be the two-letter ISO language name.</param>
    /// <returns></returns>
    public static RtEntityQueryOptions Create(LogicalOperators logicalOperator = LogicalOperators.And, string language = "en")
    {
        return new RtEntityQueryOptions(logicalOperator, language);
    }

    /// <summary>
    ///     Uses the given language for text search.
    /// </summary>
    /// <param name="language">The language to use for text search. This text has to be the two letter ISO language name.</param>
    /// <returns></returns>
    public RtEntityQueryOptions UseLanguage(string language)
    {
        Language = language;
        return this;
    }

    /// <summary>
    ///     Adds a sort order to the query.
    /// </summary>
    /// <param name="attributePath">Path of attribute to sort</param>
    /// <param name="sortOrder">Sort order</param>
    public RtEntityQueryOptions SortOrder(string attributePath, SortOrders sortOrder)
    {
        SortOrders ??= new List<SortOrderItem>();

        SortOrders.Add(new SortOrderItem(attributePath, sortOrder));

        return this;
    }

    /// <summary>
    /// Defines global filter settings for runtime entity queries
    /// </summary>
    /// <param name="includeArchived">When true, archived entities are returned by the data operation, otherwise not</param>
    public RtEntityQueryOptions Global(bool includeArchived)
    {
        GlobalFilter = new GlobalRtEntityFilter(includeArchived);

        return this;
    }

    /// <summary>
    ///     Sets the text search filter.
    /// </summary>
    /// <param name="searchTerm">Search term for full text search.</param>
    public RtEntityQueryOptions TextSearch(object searchTerm)
    {
        TextSearchFilter = new TextSearchFilter(searchTerm);

        return this;
    }

    /// <summary>
    ///     Sets the attribute search filter.
    /// </summary>
    /// <param name="attributePaths">List of attribute paths for full text search</param>
    /// <param name="searchTerm">Search term for full text search.</param>
    public RtEntityQueryOptions AttributeSearch(IEnumerable<string> attributePaths, object searchTerm)
    {
        AttributeSearchFilter = new AttributeSearchFilter(attributePaths, searchTerm);

        return this;
    }

    /// <summary>
    ///     Groups by the given attribute paths.
    /// </summary>
    /// <param name="attributePaths">Attribute paths to group by.</param>
    /// <returns></returns>
    public FieldAggregationInput AggregateFieldGroupBy(params string[] attributePaths)
    {
        FieldAggregation = new FieldAggregationInput(attributePaths);

        return FieldAggregation;
    }

    /// <summary>
    ///     Aggregates the result
    /// </summary>
    /// <returns></returns>
    public AggregationInput AggregateResult()
    {
        ResultAggregation = new AggregationInput();

        return ResultAggregation;
    }
    
    /// <summary>
    ///     Adds a field filter to the query.
    /// </summary>
    /// <param name="attributeName">Name of attribute</param>
    /// <param name="point">Point to search for</param>
    /// <param name="minDistance">The minimum distance from the center point that the documents can be.</param>
    /// <param name="maxDistance">The maximum distance from the center point that the documents can be.</param>
    public RtEntityQueryOptions NearGeospatialFilter(string attributeName, Point point, double? minDistance, double? maxDistance)
    {
        GeospatialFilters ??= new List<GeospatialFilter>();

        GeospatialFilters.Add(new NearGeospatialFilter(attributeName,point, minDistance, maxDistance));

        return this;
    }

    /// <summary>
    ///     Sets the navigation filter mode.
    ///     <see cref="NavigationFilterMode.Filter"/>: entities without associations are filtered out (pre-pagination).
    ///     <see cref="NavigationFilterMode.Include"/>: entities without associations are kept with null values;
    ///     navigation lookups run post-pagination for better performance on large result sets.
    /// </summary>
    /// <param name="mode">The navigation filter mode to use.</param>
    public RtEntityQueryOptions UseNavigationFilterMode(NavigationFilterMode mode)
    {
        NavigationFilterMode = mode;
        return this;
    }

    /// <summary>
    ///     Disables the query result cache for this query.
    /// </summary>
    public RtEntityQueryOptions WithCachingDisabled()
    {
        DisableCaching = true;
        return this;
    }

    /// <summary>
    ///     Reads only the given attributes (AB#8902, see <see cref="SelectedAttributes" />). Called more than once, the
    ///     selections add up; names are kept in the order of their first appearance, duplicates
    ///     (case-insensitive) once. Without a call every attribute is read.
    ///     <para>
    ///         Typed getters of unselected attributes throw (a mandatory attribute that is missing from
    ///         <c>Attributes</c> raises <c>InvalidAttributeValueException</c>): select every attribute the caller
    ///         reads.
    ///     </para>
    /// </summary>
    /// <param name="attributePaths">Attribute names or paths; a path selects its root attribute as a whole.</param>
    public RtEntityQueryOptions SelectAttributes(params IEnumerable<string> attributePaths)
    {
        ArgumentNullException.ThrowIfNull(attributePaths);

        SelectedAttributes ??= new List<string>();
        foreach (var attributePath in attributePaths)
        {
            if (string.IsNullOrWhiteSpace(attributePath))
            {
                throw new ArgumentException("An attribute path must not be empty.", nameof(attributePaths));
            }

            if (!SelectedAttributes.Contains(attributePath, StringComparer.OrdinalIgnoreCase))
            {
                SelectedAttributes.Add(attributePath);
            }
        }

        return this;
    }
}
