using System.Buffers;
using System.Text.Json;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.StreamData;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>What a blueprint operation is about to write, as the input of a capture.</summary>
internal sealed class BlueprintSnapshotInput
{
    /// <summary>The seed entities the import upserts by rtId.</summary>
    public required IReadOnlyList<RtEntityTcDto> Imports { get; init; }

    /// <summary>Tenant-owned entities of which only the blueprint stamp moves.</summary>
    public IReadOnlyList<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)> Stamps { get; init; } = [];

    /// <summary>The entities the operation deletes.</summary>
    public IReadOnlyList<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)> Deletions { get; init; } = [];

    /// <summary>The blueprint version the stamps are moved to.</summary>
    public required string TargetSource { get; init; }

    /// <summary>Whether the import may blank an attribute (by rtId and attribute name).</summary>
    public Func<OctoObjectId, string, bool> IsBlankingConfirmed { get; init; } = (_, _) => false;
}

/// <summary>The result of a capture.</summary>
internal sealed record BlueprintSnapshotCapture(
    List<BlueprintSnapshotEntity> Entities,
    List<BlueprintIrreversibleReason> ArchiveReasons);

/// <summary>
/// AB#11302: reads, before a blueprint operation writes, the values it will overwrite. Read-only. The comparison is the one
/// of the preview (<see cref="BlueprintEntityComparer" />), so only attributes the import really changes are saved.
/// </summary>
internal sealed class BlueprintSnapshotBuilder(ICkCacheService ckCacheService)
{
    private const string SourceAttribute = "RtBlueprintSource";
    private const string LockedAttribute = "RtBlueprintLocked";
    private const string AppliedAtAttribute = "RtBlueprintAppliedAt";

    private const string SecretEnvelopeProperty = "secretEnvelope";
    private const string RecordIdProperty = "ckRecordId";
    private const string RecordAttributesProperty = "attributes";

    private static readonly string[] StampAttributes = [SourceAttribute, LockedAttribute, AppliedAtAttribute];

    public async Task<BlueprintSnapshotCapture> CaptureAsync(IRuntimeRepository repository, BlueprintSnapshotInput input,
        BlueprintSnapshot? pending, CancellationToken cancellationToken)
    {
        var tenantId = repository.TenantId;
        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        var stored = await ReadStoredAsync(repository, session, input, pending, cancellationToken).ConfigureAwait(false);
        var entities = new Dictionary<string, BlueprintSnapshotEntity>(StringComparer.Ordinal);
        var archiveReasons = new List<BlueprintIrreversibleReason>();

        foreach (var seed in input.Imports)
        {
            var existing = stored.Find(seed.CkTypeId, seed.RtId);
            if (existing?.CkTypeId is { } storedType && !storedType.Equals(seed.CkTypeId))
            {
                // AB#11340: the import replaces the entity by one of another type under the same rtId. Going back needs the old
                // one whole: it is saved as deleted, the new one as added.
                entities[KeyOf(storedType, seed.RtId)] =
                    await CaptureDeletedAsync(repository, session, seed.CkTypeId, existing, edgesStay: true).ConfigureAwait(false);
                existing = null;
            }

            ckCacheService.TryGetRtCkType(tenantId, seed.CkTypeId, out var ckType);
            var entity = new BlueprintSnapshotEntity
            {
                CkTypeId = seed.CkTypeId.ToString(),
                RtId = KeyOf(seed.RtId),
                WellKnownName = existing?.RtWellKnownName ?? seed.RtWellKnownName,
                Action = existing == null ? BlueprintSnapshotAction.Added : BlueprintSnapshotAction.Changed,
                StateBefore = StateOf(existing)
            };

            if (existing == null)
            {
                AddWrittenAttributes(tenantId, entity, seed, ckType);
            }
            else
            {
                if (ckType != null)
                {
                    AddChangedAttributes(tenantId, entity, seed, existing, ckType, input);
                    AddArchiveReason(tenantId, seed, existing, ckType, archiveReasons);
                }

                AddStamps(entity, existing, input.TargetSource,
                    seed.Attributes.FirstOrDefault(a => a.Id.ToString().EndsWith(LockedAttribute, StringComparison.Ordinal))
                        ?.Value as bool? ?? true);
            }

            entities[KeyOf(entity)] = entity;
        }

        await AddSeedAssociationsAsync(repository, session, input.Imports, stored, entities, cancellationToken)
            .ConfigureAwait(false);

        foreach (var (ckTypeId, rtId) in input.Stamps)
        {
            if (stored.Find(ckTypeId, rtId) is { } existing)
            {
                var entity = new BlueprintSnapshotEntity
                {
                    CkTypeId = (existing.CkTypeId ?? ckTypeId).ToString(),
                    RtId = KeyOf(rtId),
                    WellKnownName = existing.RtWellKnownName,
                    Action = BlueprintSnapshotAction.Changed,
                    StateBefore = StateOf(existing)
                };
                AddStamps(entity, existing, input.TargetSource, false);
                entities[KeyOf(entity)] = entity;
            }
        }

        foreach (var (ckTypeId, rtId) in input.Deletions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (stored.Find(ckTypeId, rtId) is { } existing)
            {
                var entity = await CaptureDeletedAsync(repository, session, ckTypeId, existing, edgesStay: false)
                    .ConfigureAwait(false);
                entities[KeyOf(entity)] = entity;
            }
        }

        if (pending != null)
        {
            TakeOverPending(tenantId, pending, entities, stored.ByStoredType);
            DropUnprotectedSecrets(tenantId, entities.Values);
        }

        return new BlueprintSnapshotCapture(entities.Values.ToList(), archiveReasons);
    }

    /// <summary>
    /// Merges a second capture, taken right before the write, into the one taken before the CK models changed. The second
    /// one knows the types and attributes the CK update brought. Returns true when <paramref name="first" /> changed.
    /// </summary>
    /// <param name="first">The saved entities; changed in place.</param>
    /// <param name="second">The entities as captured now.</param>
    /// <param name="preferSecond">
    /// True when no CK migration changed data: a value edited in between is the one the operation overwrites. Otherwise the
    /// first capture holds the original values and only what it lacks is added.
    /// </param>
    public static bool Merge(List<BlueprintSnapshotEntity> first, List<BlueprintSnapshotEntity> second, bool preferSecond)
    {
        var changed = false;
        var byId = first.ToDictionary(KeyOf, StringComparer.Ordinal);
        foreach (var entity in second)
        {
            if (!byId.TryGetValue(KeyOf(entity), out var known))
            {
                first.Add(entity);
                changed = true;
                continue;
            }

            if (preferSecond)
            {
                if (!JsonElement.DeepEquals(ToComparable(known), ToComparable(entity)))
                {
                    first[first.IndexOf(known)] = entity;
                    changed = true;
                }

                continue;
            }

            foreach (var attribute in entity.Attributes.Where(a => known.Attributes.All(k => k.Name != a.Name)))
            {
                known.Attributes.Add(attribute);
                changed = true;
            }

            foreach (var association in entity.Associations.Where(a => known.Associations.All(k => EdgeKey(k) != EdgeKey(a))))
            {
                known.Associations.Add(association);
                changed = true;
            }
        }

        return changed;
    }

    private static JsonElement ToComparable(BlueprintSnapshotEntity entity) =>
        JsonSerializer.SerializeToElement(entity, EntityBlueprintSnapshotStore.JsonOptions);

    private static string KeyOf(OctoObjectId rtId) => rtId.ToString() ?? string.Empty;

    /// <summary>An rtId is unique within its CK type only; blueprints ship the same one under two types.</summary>
    private static string KeyOf(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId) => $"{ckTypeId}@{KeyOf(rtId)}";

    private static string KeyOf(BlueprintSnapshotEntity entity) => $"{entity.CkTypeId}@{entity.RtId}";

    private static string EdgeKey(BlueprintSnapshotAssociation a) =>
        $"{a.RoleId}|{a.OriginCkTypeId}@{a.OriginRtId}|{a.TargetCkTypeId}@{a.TargetRtId}";

    /// <summary>
    /// The CK models of the update may turn an attribute into a Secret. What was saved of it before holds plain text: it is
    /// dropped and named as not restorable. Returns true when something was dropped.
    /// </summary>
    public bool DropUnprotectedSecrets(string tenantId, IEnumerable<BlueprintSnapshotEntity> entities)
    {
        var dropped = false;
        foreach (var entity in entities)
        {
            ckCacheService.TryGetRtCkType(tenantId, new RtCkId<CkTypeId>(entity.CkTypeId), out var ckType);
            foreach (var attribute in entity.Attributes)
            {
                var graph = ckType?.AllAttributes.Values.FirstOrDefault(a => a.AttributeName == attribute.Name);
                var isSecret = graph?.ValueType == AttributeValueTypesDto.Secret;
                if (HoldsPlainSecret(tenantId, attribute.Before, isSecret))
                {
                    attribute.Before = null;
                    attribute.IsOmitted = attribute.IsProtected = dropped = true;
                }

                if (HoldsPlainSecret(tenantId, attribute.Written, isSecret))
                {
                    attribute.Written = null;
                    attribute.IsProtected = dropped = true;
                }
            }
        }

        return dropped;
    }

    private bool HoldsPlainSecret(string tenantId, JsonElement? value, bool isSecret)
    {
        if (value is not { } element || element.ValueKind == JsonValueKind.Null)
        {
            return false;
        }

        if (isSecret)
        {
            return element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(SecretEnvelopeProperty, out _);
        }

        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().Any(item => HoldsPlainSecret(tenantId, item, false));
        }

        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(RecordIdProperty, out var recordId) || recordId.ValueKind != JsonValueKind.String
            || !element.TryGetProperty(RecordAttributesProperty, out var members) || members.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var graph = ResolveRecord(tenantId, new RtCkId<CkRecordId>(recordId.GetString()!));
        return members.EnumerateObject().Any(member => HoldsPlainSecret(tenantId, member.Value,
            graph?.AllAttributes.Values.FirstOrDefault(a => a.CkAttributeId.ToRtCkId().ToString() == member.Name)
                ?.ValueType == AttributeValueTypesDto.Secret));
    }

    /// <summary>
    /// The entities the tenant holds, by the type they are stored with. An rtId is unique within a collection, which a base
    /// type shares with its derived types, so the entity a seed or a deletion means is also found under another of them.
    /// </summary>
    private sealed class StoredEntities(Func<RtCkId<CkTypeId>, RtCkId<CkTypeId>> collectionOf)
    {
        private readonly Dictionary<string, RtEntity> _byCollection = new(StringComparer.Ordinal);

        public Dictionary<string, RtEntity> ByStoredType { get; } = new(StringComparer.Ordinal);

        public void Add(RtCkId<CkTypeId> collection, RtEntity entity)
        {
            ByStoredType[KeyOf(entity.CkTypeId ?? collection, entity.RtId)] = entity;
            _byCollection[KeyOf(collection, entity.RtId)] = entity;
        }

        public RtEntity? Find(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId) =>
            ByStoredType.GetValueOrDefault(KeyOf(ckTypeId, rtId))
            ?? _byCollection.GetValueOrDefault(KeyOf(collectionOf(ckTypeId), rtId));
    }

    /// <summary>The type at the root of the collection, or the type itself when the CK cache cannot tell.</summary>
    private RtCkId<CkTypeId> CollectionOf(string tenantId, RtCkId<CkTypeId> ckTypeId) =>
        ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var graph) && graph is { IsCollectionRoot: false }
            ? graph.DefiningCollectionRootCkTypeId?.ToRtCkId() ?? ckTypeId
            : ckTypeId;

    private async Task<StoredEntities> ReadStoredAsync(IRuntimeRepository repository,
        IOctoSession session, BlueprintSnapshotInput input, BlueprintSnapshot? pending, CancellationToken cancellationToken)
    {
        var ids = input.Imports.Select(e => (e.CkTypeId, e.RtId))
            .Concat(input.Stamps)
            .Concat(input.Deletions)
            .Concat((pending?.Entities ?? []).Select(e => (new RtCkId<CkTypeId>(e.CkTypeId), new OctoObjectId(e.RtId))))
            .Where(e => !e.Item2.Equals(OctoObjectId.Empty))
            .Distinct()
            .GroupBy(e => e.Item1, e => e.Item2);
        var byCollection = new Dictionary<RtCkId<CkTypeId>, HashSet<OctoObjectId>>();
        foreach (var group in ids)
        {
            if (!await IsTypeKnownAsync(repository, group.Key).ConfigureAwait(false))
            {
                // A type only the new CK model brings: the tenant cannot hold entities of it.
                continue;
            }

            var collection = CollectionOf(repository.TenantId, group.Key);
            if (!byCollection.TryGetValue(collection, out var rtIds))
            {
                byCollection[collection] = rtIds = [];
            }

            rtIds.UnionWith(group);
        }

        var stored = new StoredEntities(type => CollectionOf(repository.TenantId, type));
        foreach (var (collection, rtIds) in byCollection)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The import writes over an entity the tenant archived as well (it is exempt from the write rule for archived
            // entities) and makes it active again, so the backup must see it with its values and its state.
            var resultSet = await repository.GetRtEntitiesByIdAsync(session, collection, rtIds.ToList(),
                RtEntityQueryOptions.Create().Global(includeArchived: true)).ConfigureAwait(false);
            foreach (var entity in resultSet.Items)
            {
                stored.Add(collection, entity);
            }
        }

        return stored;
    }

    /// <summary>Only a state other than active is saved: active is what the import leaves behind.</summary>
    private static RtState? StateOf(RtEntity? existing) =>
        existing?.RtState is { } state && state != RtState.Active ? state : null;

    private async Task<bool> IsTypeKnownAsync(IRuntimeRepository repository, RtCkId<CkTypeId> ckTypeId)
    {
        try
        {
            return await repository.CreateTransientRtEntityByRtCkIdAsync(ckTypeId).ConfigureAwait(false) != null;
        }
        catch (Exception e) when (e is not OperationCanceledException && ckCacheService.IsTenantLoaded(repository.TenantId)
                                  && !ckCacheService.TryGetRtCkType(repository.TenantId, ckTypeId, out _))
        {
            // Any other failure must not pass for "the tenant holds no such entity": it stops the capture.
            return false;
        }
    }

    private CkRecordGraph? ResolveRecord(string tenantId, RtCkId<CkRecordId> recordId) =>
        ckCacheService.TryGetRtCkRecord(tenantId, recordId, out var record) ? record : null;

    private CkEnumGraph? ResolveEnum(string tenantId, CkId<CkEnumId> enumId) =>
        ckCacheService.TryGetCkEnum(tenantId, enumId, out var ckEnum) ? ckEnum : null;

    private void AddWrittenAttributes(string tenantId, BlueprintSnapshotEntity entity, RtEntityTcDto seed, CkTypeGraph? ckType)
    {
        if (ckType == null)
        {
            // Completed by the second capture, when the CK model of the type is installed.
            return;
        }

        foreach (var attribute in ckType.AllAttributes.Values)
        {
            var seedAttribute = seed.Attributes.FirstOrDefault(a => a.Id.Equals(attribute.CkAttributeId));
            var value = BlueprintEntityComparer.EffectiveSeedValue(attribute, seedAttribute);
            if (value != null && attribute.AttributeName != AppliedAtAttribute)
            {
                entity.Attributes.Add(CreateAttribute(tenantId, attribute, false, null, true, value));
            }
        }
    }

    private void AddChangedAttributes(string tenantId, BlueprintSnapshotEntity entity, RtEntityTcDto seed, RtEntity existing,
        CkTypeGraph ckType, BlueprintSnapshotInput input)
    {
        var kept = SeedBlankingDetector.Detect(seed, existing, ImportRtModelCommand.SelectGuardedAttributes(ckType))
            .Select(f => f.Attribute.AttributeName)
            .Where(name => !input.IsBlankingConfirmed(existing.RtId, name))
            .ToHashSet(StringComparer.Ordinal);
        var changed = BlueprintEntityComparer.Compare(seed, existing, ckType,
            v => ImportRtModelCommand.ToTransportValue(ckCacheService, tenantId, v),
            id => ResolveEnum(tenantId, id), id => ResolveRecord(tenantId, id));
        foreach (var name in changed.Select(c => c.AttributeName).Where(n => !kept.Contains(n)))
        {
            var attribute = ckType.AllAttributes.Values.First(a => a.AttributeName == name);
            var hadValue = existing.Attributes.TryGetValue(name, out var before);
            entity.Attributes.Add(CreateAttribute(tenantId, attribute, hadValue, before, true,
                BlueprintEntityComparer.EffectiveSeedValue(attribute,
                    seed.Attributes.FirstOrDefault(a => a.Id.Equals(attribute.CkAttributeId)))));
        }

        // The import keeps a value the tenant owns, but where the entity has none the one of the seed lands. The runtime
        // state of an archived entity always comes from the seed: the comparison above lists it already.
        foreach (var attribute in ImportRtModelCommand.SelectPreservedAttributes(ckType)
                     .Where(a => !existing.Attributes.ContainsKey(a.AttributeName)
                                 && !ImportRtModelCommand.TakesRuntimeStateOfImport(a, existing)))
        {
            var value = BlueprintEntityComparer.EffectiveSeedValue(attribute,
                seed.Attributes.FirstOrDefault(a => a.Id.Equals(attribute.CkAttributeId)));
            if (value is not (null or ""))
            {
                entity.Attributes.Add(CreateAttribute(tenantId, attribute, false, null, true, value));
            }
        }
    }

    /// <summary>The time of the update is not known yet, so the written value of the applied-at stamp stays empty.</summary>
    private static void AddStamps(BlueprintSnapshotEntity entity, RtEntity existing, string targetSource, bool locked)
    {
        foreach (var name in StampAttributes)
        {
            var hadValue = existing.Attributes.TryGetValue(name, out var before);
            entity.Attributes.RemoveAll(a => a.Name == name);
            entity.Attributes.Add(new BlueprintSnapshotAttribute
            {
                Name = name,
                HadValue = hadValue,
                Before = hadValue && before != null ? JsonSerializer.SerializeToElement(before) : null,
                IsWritten = true,
                Written = name switch
                {
                    SourceAttribute => JsonSerializer.SerializeToElement(targetSource),
                    LockedAttribute => JsonSerializer.SerializeToElement(locked),
                    _ => null
                }
            });
        }
    }

    /// <summary>A column of an archive with a table can be added but never removed, so the way back is closed.</summary>
    private void AddArchiveReason(string tenantId, RtEntityTcDto seed, RtEntity existing, CkTypeGraph ckType,
        List<BlueprintIrreversibleReason> reasons)
    {
        if (!ArchiveDefinitionGuard.IsArchive(ckCacheService, tenantId, seed.CkTypeId, out _))
        {
            return;
        }

        var name = existing.RtWellKnownName ?? KeyOf(existing.RtId);
        // TakeColumnAdditions takes the added columns out of the entity it gets, so it works on a copy.
        var copy = new RtEntityTcDto
        {
            RtId = seed.RtId,
            CkTypeId = seed.CkTypeId,
            Attributes = seed.Attributes.Select(a => new RtAttributeTcDto { Id = a.Id, Value = a.Value }).ToList()
        };
        try
        {
            var added = ArchiveDefinitionGuard.TakeColumnAdditions(ckCacheService, tenantId, ckType, existing, copy);
            if (added.Count > 0)
            {
                reasons.Add(new BlueprintIrreversibleReason
                {
                    Cause = BlueprintIrreversibleCause.ArchiveChange,
                    Subject = name,
                    Message = $"The update adds the column(s) {string.Join(", ", added.Select(c => c.Key))} to archive " +
                              $"'{name}'; a column of an archive with a table cannot be removed again."
                });
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            reasons.Add(new BlueprintIrreversibleReason
            {
                Cause = BlueprintIrreversibleCause.ArchiveChange,
                Subject = name,
                Message = $"The change of archive '{name}' cannot be applied to an archive with a table."
            });
        }
    }

    private async Task AddSeedAssociationsAsync(IRuntimeRepository repository, IOctoSession session,
        IReadOnlyList<RtEntityTcDto> imports, StoredEntities stored,
        Dictionary<string, BlueprintSnapshotEntity> entities, CancellationToken cancellationToken)
    {
        // The import takes an association for stored when role and ids match, whatever CK types its ends are stored with. The
        // query needs the exact type of the origin, so it asks for every type the tenant holds the id under and for their
        // base and derived types.
        var storedTypes = stored.ByStoredType.Values.ToLookup(e => KeyOf(e.RtId), e => e.CkTypeId!);
        var relatedTypes = new Dictionary<RtCkId<CkTypeId>, List<RtCkId<CkTypeId>>>();
        // One query per role over all origins, as the import does.
        var edges = imports.SelectMany(e => (e.Associations ?? []).Select(a => (Origin: e, Association: a)));
        foreach (var role in edges.GroupBy(e => e.Association.RoleId))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var origins = role.Where(e => storedTypes.Contains(KeyOf(e.Origin.RtId)))
                .SelectMany(e => storedTypes[KeyOf(e.Origin.RtId)].Append(e.Origin.CkTypeId)
                    .SelectMany(type => RelatedTypes(repository.TenantId, type, relatedTypes))
                    .Select(type => new RtEntityId(type, e.Origin.RtId))).Distinct().ToList();
            var existing = new List<RtAssociation>();
            if (origins.Count > 0)
            {
                var resultSet = await repository.GetRtAssociationsAsync(session, origins,
                    RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, role.Key)).ConfigureAwait(false);
                existing.AddRange(resultSet.Values.SelectMany(r => r.Items));
            }

            foreach (var (origin, association) in role)
            {
                var current = existing.Where(e => e.OriginRtId.Equals(origin.RtId)).ToList();
                var target = entities[KeyOf(origin.CkTypeId, origin.RtId)].Associations;
                if (!current.Any(e => e.TargetRtId.Equals(association.TargetRtId)))
                {
                    target.Add(new BlueprintSnapshotAssociation
                    {
                        RoleId = role.Key.ToString(),
                        OriginCkTypeId = origin.CkTypeId.ToString(),
                        OriginRtId = KeyOf(origin.RtId),
                        TargetCkTypeId = association.TargetCkTypeId.ToString(),
                        TargetRtId = KeyOf(association.TargetRtId),
                        ExistsAfter = true
                    });
                }

                if (IsToOne(repository.TenantId, origin.CkTypeId, role.Key))
                {
                    // Replaced are the associations the import finds under the type of the seed that have another target. When
                    // the seed gives the entity another type, they are moved to it first: listed with the old entity.
                    var storedType = stored.Find(origin.CkTypeId, origin.RtId)?.CkTypeId ?? origin.CkTypeId;
                    var replaced = current.Where(e => !e.TargetRtId.Equals(association.TargetRtId)).ToList();
                    target.AddRange(replaced.Where(e => e.OriginCkTypeId.Equals(origin.CkTypeId))
                        .Select(e => ToSnapshot(e, existsAfter: false)));
                    if (!storedType.Equals(origin.CkTypeId))
                    {
                        var keys = replaced.Where(e => e.OriginCkTypeId.Equals(storedType))
                            .Select(e => EdgeKey(ToSnapshot(e, existsAfter: false))).ToHashSet();
                        foreach (var old in entities[KeyOf(storedType, origin.RtId)].Associations
                                     .Where(a => keys.Contains(EdgeKey(a))))
                        {
                            old.ExistsAfter = false;
                        }
                    }
                }
            }
        }
    }

    /// <summary>The type itself with its base and derived types.</summary>
    private List<RtCkId<CkTypeId>> RelatedTypes(string tenantId, RtCkId<CkTypeId> type,
        Dictionary<RtCkId<CkTypeId>, List<RtCkId<CkTypeId>>> known)
    {
        if (!known.TryGetValue(type, out var related))
        {
            related = [type];
            if (ckCacheService.TryGetRtCkType(tenantId, type, out var graph) && graph != null)
            {
                related.AddRange(graph.GetBaseTypes(false).Concat(graph.GetAllDerivedTypes(false)).Select(t => t.ToRtCkId()));
            }

            known[type] = related;
        }

        return related;
    }

    private bool IsToOne(string tenantId, RtCkId<CkTypeId> originType, RtCkId<CkAssociationRoleId> roleId) =>
        ckCacheService.TryGetRtCkType(tenantId, originType, out var ckType) && ckType != null &&
        ckType.Associations.Out.All.FirstOrDefault(a => a.CkRoleId.ToRtCkId() == roleId)?.Multiplicity
            is MultiplicitiesDto.One or MultiplicitiesDto.ZeroOrOne;

    private static BlueprintSnapshotAssociation ToSnapshot(RtAssociation association, bool existsAfter) => new()
    {
        RoleId = association.AssociationRoleId?.ToString() ?? string.Empty,
        OriginCkTypeId = association.OriginCkTypeId.ToString(),
        OriginRtId = KeyOf(association.OriginRtId),
        TargetCkTypeId = association.TargetCkTypeId.ToString(),
        TargetRtId = KeyOf(association.TargetRtId),
        ExistedBefore = true,
        ExistsAfter = existsAfter
    };

    /// <summary>The whole entity with the type it is stored with; <paramref name="addressedType" /> only when it has none.</summary>
    private async Task<BlueprintSnapshotEntity> CaptureDeletedAsync(IRuntimeRepository repository, IOctoSession session,
        RtCkId<CkTypeId> addressedType, RtEntity existing, bool edgesStay)
    {
        var ckTypeId = existing.CkTypeId ?? addressedType;
        var tenantId = repository.TenantId;
        ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var ckType);
        var entity = new BlueprintSnapshotEntity
        {
            CkTypeId = ckTypeId.ToString(),
            RtId = KeyOf(existing.RtId),
            WellKnownName = existing.RtWellKnownName,
            Action = BlueprintSnapshotAction.Deleted,
            CreatedAt = existing.RtCreationDateTime,
            StateBefore = StateOf(existing)
        };
        foreach (var (name, value) in existing.Attributes)
        {
            var attribute = ckType?.AllAttributes.Values.FirstOrDefault(a => a.AttributeName == name);
            var saved = CreateAttribute(tenantId, attribute, true, value, false, null, name);
            // The file is erased with the entity and only its reference is saved.
            saved.IsOmitted |= value != null && attribute?.ValueType == AttributeValueTypesDto.BinaryLinked;
            entity.Attributes.Add(saved);
        }

        var associations = await repository.GetRtAssociationsAsync(session, new RtEntityId(ckTypeId, existing.RtId),
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Any)).ConfigureAwait(false);
        entity.Associations.AddRange(associations.Items.Select(a => ToSnapshot(a, existsAfter: edgesStay)));
        return entity;
    }

    /// <summary>
    /// The update before this one failed half way. Where the tenant still holds what that run wrote, its original values
    /// are the ones to go back to; a value somebody changed since is not touched.
    /// </summary>
    private void TakeOverPending(string tenantId, BlueprintSnapshot pending,
        Dictionary<string, BlueprintSnapshotEntity> entities, Dictionary<string, RtEntity> stored)
    {
        foreach (var old in pending.Entities)
        {
            stored.TryGetValue(KeyOf(old), out var current);
            if (old.Action == BlueprintSnapshotAction.Deleted)
            {
                if (current == null)
                {
                    entities[KeyOf(old)] = old;
                }

                continue;
            }

            if (current == null)
            {
                continue;
            }

            if (!entities.TryGetValue(KeyOf(old), out var entity))
            {
                entity = new BlueprintSnapshotEntity
                {
                    CkTypeId = old.CkTypeId, RtId = old.RtId, WellKnownName = old.WellKnownName, Action = old.Action,
                    StateBefore = old.StateBefore
                };
                entities[KeyOf(old)] = entity;
            }

            if (old.Action == BlueprintSnapshotAction.Added && entity.Action == BlueprintSnapshotAction.Changed)
            {
                entity.Action = BlueprintSnapshotAction.Added;
                entity.StateBefore = null;
            }
            else if (old.Action == BlueprintSnapshotAction.Changed && current.RtState is null or RtState.Active)
            {
                // The failed run made the entity active and it still is: the state before that run is the one to go back to.
                entity.StateBefore = old.StateBefore;
            }

            ckCacheService.TryGetRtCkType(tenantId, new RtCkId<CkTypeId>(old.CkTypeId), out var ckType);
            foreach (var oldAttribute in old.Attributes)
            {
                var graph = ckType?.AllAttributes.Values.FirstOrDefault(a => a.AttributeName == oldAttribute.Name);
                var hasValue = current.Attributes.TryGetValue(oldAttribute.Name, out var value);
                // Compared like Written: without the secrets of a record.
                var now = new ValueConversion(id => ResolveRecord(tenantId, id), id => ResolveEnum(tenantId, id), true)
                    .ToJson(hasValue ? ImportRtModelCommand.ToTransportValue(ckCacheService, tenantId, value) : null, graph);
                if (oldAttribute.Name != AppliedAtAttribute && !SameValue(now, oldAttribute.Written))
                {
                    continue;
                }

                var attribute = entity.Attributes.FirstOrDefault(a => a.Name == oldAttribute.Name);
                if (attribute == null)
                {
                    entity.Attributes.Add(oldAttribute);
                    continue;
                }

                attribute.HadValue = oldAttribute.HadValue;
                attribute.Before = oldAttribute.Before;
                attribute.IsOmitted = oldAttribute.IsOmitted;
            }

            entity.Associations.AddRange(old.Associations
                .Where(a => entity.Associations.All(n => EdgeKey(n) != EdgeKey(a))));
        }
    }

    /// <summary>A null of the seed for a list of records is stored as an empty list, so both count as the same.</summary>
    private static bool SameValue(JsonElement? a, JsonElement? b) =>
        IsEmpty(a) || IsEmpty(b) ? IsEmpty(a) && IsEmpty(b) : JsonElement.DeepEquals(a!.Value, b!.Value);

    private static bool IsEmpty(JsonElement? value) =>
        value is not { } element || (element.ValueKind == JsonValueKind.Array && element.GetArrayLength() == 0);

    private BlueprintSnapshotAttribute CreateAttribute(string tenantId, CkTypeAttributeGraph? attribute, bool hadValue,
        object? before, bool isWritten, object? written, string? name = null)
    {
        var conversion = new ValueConversion(id => ResolveRecord(tenantId, id), id => ResolveEnum(tenantId, id), false);
        var writtenConversion = new ValueConversion(id => ResolveRecord(tenantId, id), id => ResolveEnum(tenantId, id), true);
        return new BlueprintSnapshotAttribute
        {
            Name = attribute?.AttributeName ?? name ?? string.Empty,
            HadValue = hadValue,
            Before = hadValue ? conversion.ToJson(ImportRtModelCommand.ToTransportValue(ckCacheService, tenantId, before), attribute) : null,
            IsWritten = isWritten,
            Written = isWritten ? writtenConversion.ToJson(written, attribute, isSeed: true) : null,
            IsProtected = conversion.HasSecret || writtenConversion.HasSecret || attribute is { IsReadableOutsideMethod: false },
            IsOmitted = conversion.HasOmitted
        };
    }

    /// <summary>
    /// Transport value to JSON. Record members are an object by attribute id, so two records compare equal whatever the
    /// order of their members. An encrypted secret keeps its envelope; any other secret text is left out. With
    /// <paramref name="withoutSecrets" /> no secret is part of the result, not even its envelope.
    /// </summary>
    private sealed class ValueConversion(
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord,
        Func<CkId<CkEnumId>, CkEnumGraph?> resolveEnum,
        bool withoutSecrets)
    {
        public bool HasSecret { get; private set; }

        public bool HasOmitted { get; private set; }

        public JsonElement? ToJson(object? value, CkTypeAttributeGraph? attribute, bool isSeed = false)
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                Write(writer, value, attribute, isSeed);
            }

            var element = JsonDocument.Parse(buffer.WrittenMemory.ToArray()).RootElement;
            return element.ValueKind == JsonValueKind.Null ? null : element;
        }

        private void Write(Utf8JsonWriter writer, object? value, CkTypeAttributeGraph? attribute, bool isSeed)
        {
            if (value is RtSecretValue || attribute?.ValueType == AttributeValueTypesDto.Secret)
            {
                WriteSecret(writer, value);
                return;
            }

            switch (value)
            {
                case null:
                    writer.WriteNullValue();
                    return;
                case RtRecordTcDto record:
                    WriteRecord(writer, record, isSeed);
                    return;
                case string or byte[] or JsonElement:
                    break;
                case System.Collections.IEnumerable items:
                    writer.WriteStartArray();
                    foreach (var item in items)
                    {
                        Write(writer, item, null, isSeed);
                    }

                    writer.WriteEndArray();
                    return;
            }

            if (attribute != null)
            {
                var prepared = isSeed ? BlueprintEntityComparer.ConvertLikeTheImport(attribute, value) : value;
                value = BlueprintEntityComparer.Normalise(prepared, attribute, resolveEnum);
            }

            if (value == null)
            {
                writer.WriteNullValue();
            }
            else
            {
                JsonSerializer.Serialize(writer, value, value.GetType(), RtSystemTextJsonSerializer.Default);
            }
        }

        private void WriteRecord(Utf8JsonWriter writer, RtRecordTcDto record, bool isSeed)
        {
            var graph = resolveRecord(record.CkRecordId);
            writer.WriteStartObject();
            writer.WriteString(RecordIdProperty, record.CkRecordId.ToString());
            writer.WriteStartObject(RecordAttributesProperty);
            foreach (var member in record.Attributes.Where(a => a.Value != null))
            {
                var memberGraph = graph?.AllAttributes.Values.FirstOrDefault(a => a.CkAttributeId.ToRtCkId().Equals(member.Id));
                if (memberGraph is { IsReadableOutsideMethod: false })
                {
                    HasSecret = true;
                }

                if (withoutSecrets && (member.Value is RtSecretValue || memberGraph?.ValueType == AttributeValueTypesDto.Secret))
                {
                    HasSecret = true;
                    continue;
                }

                writer.WritePropertyName(member.Id.ToString());

                Write(writer, member.Value, memberGraph, isSeed);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        private void WriteSecret(Utf8JsonWriter writer, object? value)
        {
            HasSecret = true;
            if (!withoutSecrets && value is RtSecretValue { IsProtected: true } secret)
            {
                writer.WriteStartObject();
                writer.WriteString(SecretEnvelopeProperty, secret.Envelope);
                if (secret.SetAt is { } setAt)
                {
                    writer.WriteString("setAt", setAt);
                }

                writer.WriteEndObject();
                return;
            }

            if (value != null && value is not "")
            {
                HasOmitted = true;
            }

            writer.WriteNullValue();
        }
    }
}
