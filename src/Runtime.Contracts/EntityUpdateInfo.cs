using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Contracts;

/// <summary>
///     Represents an entity update info.
/// </summary>
/// <typeparam name="TEntity"></typeparam>
public class EntityUpdateInfo<TEntity> : IEntityUpdateInfo<TEntity>
    where TEntity : RtEntity
{
    [Newtonsoft.Json.JsonConstructor]
    [System.Text.Json.Serialization.JsonConstructor]
    private EntityUpdateInfo(OctoObjectId? rtId, RtCkId<CkTypeId> ckTypeId, TEntity? rtEntity, EntityModOptions modOption,
        IReadOnlyCollection<string>? clearSecretAttributes = null,
        IReadOnlyCollection<RtRecordArrayItemUpdate>? recordArrayItemUpdates = null,
        ulong? expectedRtVersion = null)
    {
        RtId = rtId;
        ExpectedRtVersion = expectedRtVersion;
        CkTypeId = ckTypeId;
        ModOption = modOption;
        RtEntity = rtEntity;
        ClearSecretAttributes = NormaliseClearList(clearSecretAttributes);
        RecordArrayItemUpdates = NormaliseItemUpdates(recordArrayItemUpdates);
        RefuseFullWriteOfAttributeProjection();
    }

    private EntityUpdateInfo(RtEntityId rtEntityId, TEntity rtEntity, EntityModOptions modOption)
        : this(rtEntityId, modOption)
    {
        RtEntity = rtEntity;
        RefuseFullWriteOfAttributeProjection();
    }

    private EntityUpdateInfo(RtEntityId rtEntityId, TEntity rtEntity, EntityModOptions modOption,
        AttributeNewerThanGuard? updateGuard, IEnumerable<string>? clearSecretAttributes)
        : this(rtEntityId, modOption)
    {
        RtEntity = rtEntity;
        UpdateGuard = updateGuard;
        ClearSecretAttributes = NormaliseClearList(clearSecretAttributes);
        RefuseFullWriteOfAttributeProjection();
    }

    private EntityUpdateInfo(RtEntityId rtEntityId, TEntity rtEntity, EntityModOptions modOption,
        ulong expectedRtVersion)
        : this(rtEntityId, modOption)
    {
        RtEntity = rtEntity;
        ExpectedRtVersion = expectedRtVersion;
        RefuseFullWriteOfAttributeProjection();
    }

    private EntityUpdateInfo(RtEntityId rtEntityId, TEntity rtEntity,
        IEnumerable<RtRecordArrayItemUpdate> recordArrayItemUpdates, IEnumerable<string>? clearSecretAttributes)
        : this(rtEntityId, rtEntity, EntityModOptions.Update)
    {
        RecordArrayItemUpdates = NormaliseItemUpdates(recordArrayItemUpdates);
        ClearSecretAttributes = NormaliseClearList(clearSecretAttributes);
    }

    private EntityUpdateInfo(RtCkId<CkTypeId> ckTypeId, TEntity rtEntity, EntityModOptions modOption)
    {
        CkTypeId = ckTypeId;
        RtEntity = rtEntity;
        ModOption = modOption;
        RefuseFullWriteOfAttributeProjection();
    }

    private EntityUpdateInfo(RtEntityId rtEntityId, EntityModOptions modOption)
    {
        RtId = rtEntityId.RtId;
        CkTypeId = rtEntityId.CkTypeId;
        ModOption = modOption;
    }

    /// <summary>
    ///     AB#8902: an insert or replace writes the whole entity, so an entity read with an attribute selection
    ///     (<see cref="RepositoryEntities.RtEntity.IsAttributeProjection" />) would silently drop
    ///     the attributes it does not hold. Refused here, where every insert and replace of the engine is created,
    ///     before anything is written; a partial update writes only the attributes the entity holds and stays allowed.
    /// </summary>
    private void RefuseFullWriteOfAttributeProjection()
    {
        if (RtEntity is { IsAttributeProjection: true } &&
            ModOption is EntityModOptions.Insert or EntityModOptions.Replace)
        {
            throw RuntimeRepositoryException.FullWriteOfAttributeProjection(
                new RtEntityId(CkTypeId, RtId ?? RtEntity.RtId), ModOption);
        }
    }

    /// <inheritdoc />
    public TEntity? RtEntity { get; }

    /// <inheritdoc />
    public OctoObjectId? RtId { get; }
    
    /// <inheritdoc />
    public RtCkId<CkTypeId> CkTypeId { get; }

    /// <summary>
    ///     MOD option.
    /// </summary>
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Include)]
    public EntityModOptions ModOption { get; }

    /// <inheritdoc />
    /// <remarks>
    ///     Not serialized — the guard is meaningful only in-process at write time, not on the
    ///     wire. Cross-process consumers should call <see cref="CreateConditionalUpdate" />
    ///     themselves if they need OCC.
    /// </remarks>
    [Newtonsoft.Json.JsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public AttributeNewerThanGuard? UpdateGuard { get; }

    /// <inheritdoc />
    /// <remarks>
    ///     Serialized (both Newtonsoft and System.Text.Json) so an expected version survives a hop between processes;
    ///     omitted from the wire when not set, so the shape of every existing update info is unchanged.
    /// </remarks>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ulong? ExpectedRtVersion { get; }

    /// <inheritdoc />
    /// <remarks>
    ///     Serialized (both Newtonsoft and System.Text.Json) so the clear list survives a hop between
    ///     processes; omitted from the wire when not set.
    /// </remarks>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyCollection<string>? ClearSecretAttributes { get; }

    /// <inheritdoc />
    /// <remarks>
    ///     Serialized (both Newtonsoft and System.Text.Json); omitted from the wire when not set, so the shape of
    ///     every existing update info is unchanged.
    /// </remarks>
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyCollection<RtRecordArrayItemUpdate>? RecordArrayItemUpdates { get; }

    /// <inheritdoc />
    public RtEntityId GetRtEntityId()
    {
        if (RtId == null)
        {
            throw new InvalidOperationException("RtId is null");
        }
        
        return new RtEntityId(CkTypeId, RtId.Value);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for insert.
    /// </summary>
    /// <param name="ckTypeId">Type identifier of the construction kit</param>
    /// <param name="rtEntity">Runtime entity to insert</param>
    /// <returns></returns>
    public static EntityUpdateInfo<TEntity> CreateInsert(RtCkId<CkTypeId> ckTypeId, TEntity rtEntity)
    {
        return new EntityUpdateInfo<TEntity>(ckTypeId, rtEntity, EntityModOptions.Insert);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for insert.
    /// </summary>
    /// <param name="rtEntity">Runtime entity to insert</param>
    /// <returns></returns>
    public static EntityUpdateInfo<TEntity> CreateInsert(TEntity rtEntity)
    {
        return new EntityUpdateInfo<TEntity>(rtEntity.ToRtEntityId(), rtEntity, EntityModOptions.Insert);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for delete.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <returns></returns>
    public static EntityUpdateInfo<TEntity> CreateDelete(RtEntityId rtEntityId)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, EntityModOptions.Delete);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for update.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to update</param>
    /// <returns></returns>
    public static EntityUpdateInfo<TEntity> CreateUpdate(RtEntityId rtEntityId, TEntity rtEntity)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Update);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for a
    ///     conditional update guarded by <paramref name="updateGuard" />. The write is
    ///     applied only if the persisted value at <see cref="AttributeNewerThanGuard.AttributePath" />
    ///     is missing, null, or less than or equal to
    ///     <see cref="AttributeNewerThanGuard.NewValue" />. Otherwise the write is silently
    ///     skipped — the caller can detect this via the matched-count returned from the
    ///     repository.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to update</param>
    /// <param name="updateGuard">Guard that gates the write — see <see cref="AttributeNewerThanGuard" /></param>
    public static EntityUpdateInfo<TEntity> CreateConditionalUpdate(RtEntityId rtEntityId, TEntity rtEntity,
        AttributeNewerThanGuard updateGuard)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Update, updateGuard, null);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for an update that is applied only if
    ///     the stored entity still has <paramref name="expectedRtVersion" /> (optimistic concurrency, AB#7769, see
    ///     <see cref="ExpectedRtVersion" />). On success the stored version becomes <c>expectedRtVersion + 1</c>;
    ///     otherwise the repository throws <see cref="RtVersionConflictException" /> and writes nothing.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to update</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    public static EntityUpdateInfo<TEntity> CreateUpdate(RtEntityId rtEntityId, TEntity rtEntity,
        ulong expectedRtVersion)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Update, expectedRtVersion);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for a replace that is applied only if
    ///     the stored entity still has <paramref name="expectedRtVersion" /> (optimistic concurrency, AB#7769, see
    ///     <see cref="ExpectedRtVersion" />). On success the stored version becomes <c>expectedRtVersion + 1</c>
    ///     (the version of <paramref name="rtEntity" /> is set accordingly); otherwise the repository throws
    ///     <see cref="RtVersionConflictException" /> and writes nothing.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to replace</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    public static EntityUpdateInfo<TEntity> CreateReplace(RtEntityId rtEntityId, TEntity rtEntity,
        ulong expectedRtVersion)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Replace, expectedRtVersion);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for update that also clears
    ///     the listed <c>Secret</c> attributes (AB#5532, see <see cref="ClearSecretAttributes" />).
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to update (may carry no attributes when only clearing)</param>
    /// <param name="clearSecretAttributes">Names (PascalCase) of the Secret attributes to clear</param>
    public static EntityUpdateInfo<TEntity> CreateUpdate(RtEntityId rtEntityId, TEntity rtEntity,
        IEnumerable<string>? clearSecretAttributes)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Update, null,
            clearSecretAttributes);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for replace.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to replace</param>
    /// <returns></returns>
    public static EntityUpdateInfo<TEntity> CreateReplace(RtEntityId rtEntityId, TEntity rtEntity)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Replace);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for replace that also clears
    ///     the listed <c>Secret</c> attributes (AB#5532). Without a clear entry a replace keeps a stored
    ///     secret the incoming entity omits or sends as <c>""</c>.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity to replace</param>
    /// <param name="clearSecretAttributes">Names (PascalCase) of the Secret attributes to clear</param>
    public static EntityUpdateInfo<TEntity> CreateReplace(RtEntityId rtEntityId, TEntity rtEntity,
        IEnumerable<string>? clearSecretAttributes)
    {
        return new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, EntityModOptions.Replace, null,
            clearSecretAttributes);
    }

    /// <summary>
    ///     Creates a new instance of <see cref="EntityUpdateInfo{TEntity}" /> for update that changes single items of
    ///     <c>RecordArray</c> attributes atomically, without reading the stored entity (AB#7445, see
    ///     <see cref="RtRecordArrayItemUpdate" />). <paramref name="rtEntity" /> carries regular attribute updates
    ///     that are written in the same statement; it may carry no attributes when only items are updated.
    /// </summary>
    /// <param name="rtEntityId">Runtime entity identifier for runtime id and construction kit type</param>
    /// <param name="rtEntity">Runtime entity with regular attribute updates (may carry no attributes)</param>
    /// <param name="recordArrayItemUpdates">The item updates; at least one</param>
    /// <param name="clearSecretAttributes">Names (PascalCase) of Secret attributes to clear in the same statement (AB#5532)</param>
    public static EntityUpdateInfo<TEntity> CreateRecordArrayItemUpdate(RtEntityId rtEntityId, TEntity rtEntity,
        IEnumerable<RtRecordArrayItemUpdate> recordArrayItemUpdates, IEnumerable<string>? clearSecretAttributes = null)
    {
        ArgumentNullException.ThrowIfNull(recordArrayItemUpdates);
        var info = new EntityUpdateInfo<TEntity>(rtEntityId, rtEntity, recordArrayItemUpdates, clearSecretAttributes);
        if (info.RecordArrayItemUpdates == null)
        {
            throw new ArgumentException("At least one record array item update is required.",
                nameof(recordArrayItemUpdates));
        }

        return info;
    }

    private static IReadOnlyCollection<RtRecordArrayItemUpdate>? NormaliseItemUpdates(
        IEnumerable<RtRecordArrayItemUpdate>? itemUpdates)
    {
        if (itemUpdates == null)
        {
            return null;
        }

        var list = itemUpdates.Where(u => u != null).ToList();
        return list.Count == 0 ? null : list.AsReadOnly();
    }

    private static IReadOnlyCollection<string>? NormaliseClearList(IEnumerable<string>? clearSecretAttributes)
    {
        if (clearSecretAttributes == null)
        {
            return null;
        }

        var list = clearSecretAttributes
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return list.Count == 0 ? null : list.AsReadOnly();
    }
}