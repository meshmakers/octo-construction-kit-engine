using System.Diagnostics;
using System.Text.Json.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

// ReSharper disable UnusedAutoPropertyAccessor.Global

namespace Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;

/// <summary>
///     Represents a construction kit attribute of a type, record or association role in the dependency graph
/// </summary>
[DebuggerDisplay("Name = {" + nameof(AttributeName) + "}, CkAttributeId = {" + nameof(CkAttributeId) + "}")]
public class CkTypeAttributeGraph
{
    private AttributeOwnershipDto _ownership;

    /// <summary>
    ///     Creates a new instance of <see cref="CkTypeAttributeGraph" />.
    /// </summary>
    /// <param name="ckAttributeId"></param>
    /// <param name="ckTypeAttributeDto"></param>
    /// <param name="ckAttributeGraph"></param>
    public CkTypeAttributeGraph(CkId<CkAttributeId> ckAttributeId, CkTypeAttributeDto ckTypeAttributeDto, CkAttributeGraph ckAttributeGraph)
    {
        CkAttributeId = ckAttributeId;
        AttributeName = ckTypeAttributeDto.AttributeName;
        AutoCompleteValues = ckTypeAttributeDto.AutoCompleteValues ?? ckTypeAttributeDto.AutoCompleteValues ?? [];
        AutoIncrementReference = ckTypeAttributeDto.AutoIncrementReference;
        ValueType = ckAttributeGraph.ValueType;
        ValueCkRecordId = ckAttributeGraph.ValueCkRecordId;
        ValueCkEnumId = ckAttributeGraph.ValueCkEnumId;
        DefaultValues = ckAttributeGraph.DefaultValues;
        // AB#5187: the assignment's override wins, the definition is the default.
        Ownership = AttributeOwnership.Resolve(ckTypeAttributeDto.Ownership, ckAttributeGraph.Ownership);
        IsOptional = ckTypeAttributeDto.IsOptional;
        Description = ckAttributeGraph.Description;
        MetaData = ckAttributeGraph.MetaData;
        // CK v2 (AB#5668): effective access of the assignment, ReadWrite when not declared.
        Access = AttributeAccess.Resolve(ckTypeAttributeDto.Access);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="CkTypeAttributeGraph" />.
    /// </summary>
    /// <param name="ckAttributeId"></param>
    /// <param name="attributeName"></param>
    /// <param name="autoCompleteValues"></param>
    /// <param name="valueType"></param>
    /// <param name="valueCkRecordId"></param>
    /// <param name="valueCkEnumId"></param>
    /// <param name="autoIncrementReference"></param>
    /// <param name="metaData"></param>
    /// <param name="defaultValues"></param>
    /// <param name="isOptional"></param>
    /// <param name="description"></param>
    /// <param name="isRuntimeState">
    /// DEPRECATED alias for <see cref="Ownership"/>, kept so CK caches and callers that pre-date
    /// AB#5187 keep working: it seeds <see cref="Ownership"/>, and a deserialized <c>ownership</c>
    /// key, when present, then overwrites it.
    /// Trailing + defaulted so existing positional callers (e.g. the mesh-adapter SDK tests
    /// that build a <see cref="CkTypeAttributeGraph"/> directly) compile unchanged. STJ binds
    /// the constructor by parameter name, so the JSON wire format is unaffected.
    /// </param>
    [JsonConstructor]
    public CkTypeAttributeGraph(CkId<CkAttributeId> ckAttributeId, string attributeName, IReadOnlyCollection<object>? autoCompleteValues,
        AttributeValueTypesDto valueType, CkId<CkRecordId>? valueCkRecordId, CkId<CkEnumId>? valueCkEnumId,
        string? autoIncrementReference, ICollection<CkAttributeMetaDataDto>? metaData,
        ICollection<object>? defaultValues, bool isOptional, string? description, bool isRuntimeState = false)
    {
        CkAttributeId = ckAttributeId;
        AttributeName = attributeName;
        AutoCompleteValues = autoCompleteValues ?? new List<object>();
        AutoIncrementReference = autoIncrementReference;
        ValueType = valueType;
        ValueCkRecordId = valueCkRecordId;
        ValueCkEnumId = valueCkEnumId;
        DefaultValues = defaultValues;
        // `ownership` is not a constructor parameter: STJ requires a parameter's type to
        // match its property's, and a nullable parameter cannot bind to the non-nullable resolved
        // property. It is deserialized through the property setter instead, which STJ applies
        // AFTER the constructor — so a cache written by an older engine (no `ownership` key) keeps
        // the value resolved here from the deprecated alias, and a current cache overwrites it
        // with the exact declared value.
        Ownership = AttributeOwnership.Resolve(null, isRuntimeState);
        MetaData = metaData;
        IsOptional = isOptional;
        Description = description;
    }

    /// <summary>
    ///     Gets or sets the CK attribute id.
    /// </summary>
    public CkId<CkAttributeId> CkAttributeId { get; }

    /// <summary>
    ///     Gets or sets the name of the attribute.
    /// </summary>
    public string AttributeName { get; }

    /// <summary>
    ///     Gets or sets a list of values that are used for auto completion.
    /// </summary>
    public IReadOnlyCollection<object> AutoCompleteValues { get; }

    /// <summary>
    ///     If auto completion is enabled, this property defines the attribute that is used as a reference for the auto completion values.
    /// </summary>
    public string? AutoIncrementReference { get; }

    /// <summary>
    ///     Value type of the attribute
    /// </summary>
    public AttributeValueTypesDto ValueType { get; }

    /// <summary>
    ///     Defines the record of the attribute if the value type is a model.
    /// </summary>
    public CkId<CkRecordId>? ValueCkRecordId { get; }

    /// <summary>
    ///     Defines the record of the attribute if the value type is a model.
    /// </summary>
    public CkId<CkEnumId>? ValueCkEnumId { get; }

    /// <summary>
    ///     Default value of the attribute
    /// </summary>
    public ICollection<object>? DefaultValues { get; }

    /// <summary>
    ///     EFFECTIVE ownership of this attribute assignment (AB#5187): the assignment's
    ///     <see cref="CkTypeAttributeDto.Ownership"/> override when declared, otherwise the
    ///     attribute definition's <see cref="CkAttributeGraph.Ownership"/>. This is the value both
    ///     consumers read — upsert preservation and <c>ExportRt</c> exclusion — each through its
    ///     own predicate.
    /// </summary>
    /// <remarks>
    ///     A <see cref="AttributeValueTypesDto.Secret" /> attribute is always
    ///     <see cref="AttributeOwnershipDto.Secret" /> (AB#5528): the setter coerces any other value,
    ///     so neither an unset ownership nor a stale cache entry can turn a credential into a
    ///     seed-owned, exported value. The compiler reports a declared non-Secret ownership on a
    ///     Secret attribute as an error.
    /// </remarks>
    public AttributeOwnershipDto Ownership
    {
        get => _ownership;
        set => _ownership = AttributeOwnership.ResolveForValueType(ValueType, value);
    }

    /// <summary>
    ///     DEPRECATED mirror of <see cref="Ownership"/> meaning "preserved on Upsert". Kept for
    ///     the JSON cache wire format and for consumers that pre-date AB#5187. NOTE it is NOT the
    ///     export predicate any more: a <see cref="AttributeOwnershipDto.TenantOwned"/> attribute
    ///     mirrors as <c>true</c> here and is still exported. Use
    ///     <see cref="AttributeOwnership.IsExcludedFromExport"/> for that question.
    /// </summary>
    public bool IsRuntimeState => Ownership.IsPreservedOnUpsert();

    /// <summary>
    ///     CK v2 (AB#5668): EFFECTIVE access of this assignment — the declared
    ///     <see cref="CkTypeAttributeDto.Access" />, otherwise <see cref="CkAttributeAccessDto.ReadWrite" />.
    ///     Use the <see cref="AttributeAccess" /> predicates to evaluate it.
    /// </summary>
    /// <remarks>
    ///     Like <see cref="Ownership" />, <c>access</c> is not a <c>[JsonConstructor]</c> parameter: it is
    ///     deserialized through this init setter, which STJ applies after the constructor. A cache written by an
    ///     engine that pre-dates CK v2 has no <c>access</c> key and keeps the default
    ///     <see cref="CkAttributeAccessDto.ReadWrite" />.
    /// </remarks>
    public CkAttributeAccessDto Access { get; init; }

    /// <summary>
    ///     AB#7767: true when the value may be read outside a CK method (not <see cref="CkAttributeAccessDto.Hidden" />).
    ///     Consumers such as the RT export, the mesh adapter and the MCP service ask this instead of testing
    ///     <see cref="Access" /> inline.
    /// </summary>
    /// <remarks>
    ///     AB#10520: also <c>false</c> for an attribute of <see cref="WithheldAttributeValues" /> (the stored client and
    ///     API resource secret values), whose declared access is not Hidden. Writes are unaffected.
    /// </remarks>
    [JsonIgnore]
    public bool IsReadableOutsideMethod => AttributeAccess.IsReadableOutsideMethod(Access) && !IsWithheldValue;

    /// <summary>
    ///     True when the attribute appears in GraphQL output types: not <see cref="CkAttributeAccessDto.Hidden" /> and not
    ///     withheld (<see cref="WithheldAttributeValues" />, AB#10520). Same answer as <see cref="IsReadableOutsideMethod" />,
    ///     named for the question GraphQL asks.
    /// </summary>
    [JsonIgnore]
    public bool IsExposedInOutput => IsReadableOutsideMethod;

    /// <summary>
    ///     AB#10520: true when the value is withheld from every generic read path although the declared access is not
    ///     Hidden (<see cref="WithheldAttributeValues" />).
    /// </summary>
    [JsonIgnore]
    public bool IsWithheldValue => WithheldAttributeValues.IsWithheld(CkAttributeId);

    /// <summary>
    ///     AB#7767: true when the value may be written outside a CK method — by an import, a seed or a migration step
    ///     (<see cref="CkAttributeAccessDto.ReadWrite" /> and <see cref="CkAttributeAccessDto.ReadOnly" />; not
    ///     <see cref="CkAttributeAccessDto.MethodOnly" /> or <see cref="CkAttributeAccessDto.Hidden" />).
    /// </summary>
    [JsonIgnore]
    public bool IsWritableOutsideMethod => AttributeAccess.IsWritableOutsideMethod(Access);

    /// <summary>
    ///     If true, the attribute is optional, that means it can be null
    /// </summary>
    public bool IsOptional { get; }

    /// <summary>
    ///     Optional meta data of the attribute
    /// </summary>
    public ICollection<CkAttributeMetaDataDto>? MetaData { get; }

    /// <summary>
    ///     An optional description of the attribute
    /// </summary>
    public string? Description { get; }
}