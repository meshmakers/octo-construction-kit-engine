using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.RuleEngine;
using Meshmakers.Octo.Runtime.Engine.Messages;
using Meshmakers.Octo.Runtime.Engine.Secrets;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     Implementation of <see cref="IBulkRtMutation" />
/// </summary>
internal class BulkRtMutation(
    IEntityRuleEngine entityRuleEngine,
    IGraphRuleEngine graphRuleEngine,
    IEnumerable<IPreDocumentModification<RtEntity>> preDocumentModifications,
    ISecretWriteNormalizer secretWriteNormalizer,
    IEnumerable<IPreDocumentUpdateValidation<RtEntity>>? preDocumentUpdateValidations = null,
    IEnumerable<IPreDocumentUpdateModification<RtEntity>>? preDocumentUpdateModifications = null)
    : IBulkRtMutation
{
    private readonly List<IPreDocumentModification<RtEntity>> _preDocumentModifications =
        preDocumentModifications.ToList();

    private readonly List<IPreDocumentUpdateValidation<RtEntity>> _preDocumentUpdateValidations =
        preDocumentUpdateValidations?.ToList() ?? [];

    private readonly List<IPreDocumentUpdateModification<RtEntity>> _preDocumentUpdateModifications =
        preDocumentUpdateModifications?.ToList() ?? [];

    /// <inheritdoc />
    public ISecretWriteNormalizer SecretWriteNormalizer => secretWriteNormalizer;

    /// <inheritdoc />
    public Task ApplyChangesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList, BulkRtMutationOptions options)
    {
        return ApplyChangesAsync(session, repositoryDataSource, ckCacheService, entityUpdateInfoList,
            associationUpdateInfoList, options, new OperationResult());
    }

    /// <inheritdoc />
    public async Task ApplyChangesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList, BulkRtMutationOptions options,
        OperationResult callerResult)
    {
        foreach (var entityUpdateInfo in entityUpdateInfoList)
        {
            if (entityUpdateInfo.RtEntity != null)
            {
                entityUpdateInfo.RtEntity.CkTypeId = entityUpdateInfo.CkTypeId;
            }
        }

        OperationResult operationResult = new();
        OriginFileResolver originFileResolver = new("-");
        var entityValidatorResult = await entityRuleEngine.ValidateAsync(repositoryDataSource.TenantId,
            entityUpdateInfoList, originFileResolver, operationResult).ConfigureAwait(false);

        var graphValidationResult =
            await graphRuleEngine
                .ValidateAsync(session, repositoryDataSource, entityUpdateInfoList, associationUpdateInfoList,
                    originFileResolver,
                    operationResult)
                .ConfigureAwait(false);

        RuntimeRepositoryException.ThrowIfOperationResultError(operationResult);

        if (options.BeforeApplyAsync != null)
        {
            await options.BeforeApplyAsync().ConfigureAwait(false);
        }

        // Released documents are locked for every write of the batch: before anything is written, after the write
        // funnel answered a target the caller may not see as missing. Not a hook and not skipped by any option or
        // identity: a batch that changes a released document is refused as a whole.
        var stornoReleases = await ReleasedDocumentLock.CheckMutationAsync(session, repositoryDataSource,
            ckCacheService, entityValidatorResult, graphValidationResult, options).ConfigureAwait(false);

        // The updates a guard or a missing record-array item skipped: a storno they would release stays a draft.
        var skippedUpdates = new HashSet<RtEntityId>();
        await ApplyRtEntityChangesAsync(session, repositoryDataSource, ckCacheService, entityValidatorResult, options,
                callerResult, skippedUpdates)
            .ConfigureAwait(false);
        await ApplyRtAssociationChangesAsync(session, repositoryDataSource, graphValidationResult,
                entityValidatorResult.RtEntitiesToDelete)
            .ConfigureAwait(false);

        await WriteStornoAuditEntriesAsync(session, repositoryDataSource, ckCacheService,
                ReleasedDocumentLock.WithoutSkipped(session, repositoryDataSource, ckCacheService, stornoReleases,
                    skippedUpdates))
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     The <c>Storno</c> entries of the document audit trail (design note 1.5): for every storno the batch released,
    ///     one entry on the original and one on the storno, each referencing the other. Written in the session of the
    ///     batch, after its writes, so inside a transaction an abort leaves none; past the write funnel, because the
    ///     append-only lock refuses every insert of an audit entry that does not come from the engine.
    /// </summary>
    private static async Task WriteStornoAuditEntriesAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource, ICkCacheService ckCacheService,
        IReadOnlyList<ReleasedDocumentLock.StornoRelease> stornoReleases)
    {
        if (stornoReleases.Count == 0 ||
            !DocumentAuditTrail.TryGetGraph(ckCacheService, repositoryDataSource.TenantId, out var auditGraph))
        {
            return;
        }

        var caller = session.GetSecurityContext();
        var utcNow = DateTime.UtcNow;
        var entries = new List<RtEntity>(stornoReleases.Count * 2);
        foreach (var release in stornoReleases)
        {
            entries.Add(DocumentAuditTrail.CreateEntry(auditGraph, caller, release.Original,
                DocumentAuditTrail.StornoAction, utcNow, new Dictionary<string, object?>
                {
                    [DocumentAuditTrail.ReferenceRtIdAttribute] = release.Storno.RtId.ToString()
                }));
            entries.Add(DocumentAuditTrail.CreateEntry(auditGraph, caller, release.Storno,
                DocumentAuditTrail.StornoAction, utcNow, new Dictionary<string, object?>
                {
                    [DocumentAuditTrail.ReferenceRtIdAttribute] = release.Original.RtId.ToString()
                }));
        }

        await DocumentAuditTrail.InsertAsync(session, repositoryDataSource, auditGraph, entries).ConfigureAwait(false);
    }

    private async Task ApplyRtEntityChangesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        EntityRuleEngineResult<RtEntity> entityRuleEngineResult, BulkRtMutationOptions options,
        OperationResult callerResult, HashSet<RtEntityId> skippedUpdates)
    {
        // AB#9755: partial updates are checked before anything of the batch is written (deletes included), so a
        // refused update leaves the whole batch unwritten.
        await ValidateUpdatesAsync(session, repositoryDataSource, entityRuleEngineResult.RtEntitiesToUpdate, options)
            .ConfigureAwait(false);

        if (entityRuleEngineResult.RtEntitiesToDelete.Any())
        {
            await DeleteRtEntityAsync(session, repositoryDataSource, ckCacheService,
                entityRuleEngineResult.RtEntitiesToDelete, options).ConfigureAwait(false);
        }

        if (entityRuleEngineResult.RtEntitiesToUpdate.Any())
        {
            // E.g. the number of a document the update releases, written in the same statement.
            await ModifyUpdatesAsync(session, repositoryDataSource, entityRuleEngineResult.RtEntitiesToUpdate, options)
                .ConfigureAwait(false);

            await UpdateRtEntities(session, repositoryDataSource, ckCacheService,
                entityRuleEngineResult.RtEntitiesToUpdate, entityRuleEngineResult.UpdateGuards,
                entityRuleEngineResult.RecordArrayItemUpdates, entityRuleEngineResult.ExpectedRtVersions,
                callerResult, skippedUpdates)
                .ConfigureAwait(false);
        }

        if (entityRuleEngineResult.RtEntitiesToReplace.Any())
        {
            await ReplaceRtEntities(session, repositoryDataSource, ckCacheService,
                entityRuleEngineResult.RtEntitiesToReplace, entityRuleEngineResult.ExpectedRtVersions, options)
                .ConfigureAwait(false);
        }

        if (entityRuleEngineResult.RtEntitiesToInsert.Any())
        {
            await InsertRtEntitiesAsync(session, repositoryDataSource, ckCacheService,
                entityRuleEngineResult.RtEntitiesToInsert, options).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Runs the <see cref="IPreDocumentUpdateValidation{TDocument}" /> hooks over the partial updates (AB#9755): the
    ///     pre-document modifications run on insert and replace only, so without this a partial update could store a
    ///     configuration they refuse. Skipped like the modifications when they are disabled (restore, raw import).
    /// </summary>
    private async Task ValidateUpdatesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IReadOnlyDictionary<RtEntityId, RtEntity> rtEntitiesToUpdate, BulkRtMutationOptions options)
    {
        if (_preDocumentUpdateValidations.Count == 0 || rtEntitiesToUpdate.Count == 0 ||
            options.DisablePreDocumentModifications)
        {
            return;
        }

        var partialEntities = ToPartialEntities(rtEntitiesToUpdate);
        foreach (var validation in _preDocumentUpdateValidations)
        {
            await validation.RunAsync(session, repositoryDataSource, partialEntities).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Runs the <see cref="IPreDocumentUpdateModification{TDocument}" /> hooks over the partial updates,
    ///     after the validations and before the write: what they set on a partial document is written in the same
    ///     statement. Skipped like the other modifications when they are disabled (restore, raw import).
    /// </summary>
    private async Task ModifyUpdatesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IReadOnlyDictionary<RtEntityId, RtEntity> rtEntitiesToUpdate, BulkRtMutationOptions options)
    {
        if (_preDocumentUpdateModifications.Count == 0 || rtEntitiesToUpdate.Count == 0 ||
            options.DisablePreDocumentModifications)
        {
            return;
        }

        var partialEntities = ToPartialEntities(rtEntitiesToUpdate);
        foreach (var modification in _preDocumentUpdateModifications)
        {
            await modification.ModifyUpdatesAsync(session, repositoryDataSource, partialEntities)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The partial documents of the updates, each with the <c>RtId</c> and <c>CkTypeId</c> of its target key.</summary>
    private static List<RtEntity> ToPartialEntities(IReadOnlyDictionary<RtEntityId, RtEntity> rtEntitiesToUpdate)
    {
        var partialEntities = new List<RtEntity>(rtEntitiesToUpdate.Count);
        foreach (var (rtEntityId, rtEntity) in rtEntitiesToUpdate)
        {
            rtEntity.RtId = rtEntityId.RtId;
            rtEntity.CkTypeId = rtEntityId.CkTypeId;
            partialEntities.Add(rtEntity);
        }

        return partialEntities;
    }

    private async Task InsertRtEntitiesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IEnumerable<RtEntity> rtEntityList,
        BulkRtMutationOptions options)
    {
        var rtEntities = rtEntityList.ToList();
        rtEntities.ForEach(x => x.RtCreationDateTime = DateTime.Now);
        rtEntities.ForEach(x => x.RtChangedDateTime = x.RtCreationDateTime);
        rtEntities.ForEach(x => { x.CkTypeId ??= x.GetRtCkTypeId(); });

        // User sessions always stamp the caller (a client-supplied value must never win); system
        // sessions keep a provided value so import/restore round-trips the original creator.
        var securityContext = session.GetSecurityContext();
        if (!securityContext.IsSystem)
        {
            rtEntities.ForEach(x => x.RtCreatedBy = securityContext.SubjectId);
        }

        if (!options.DisablePreDocumentModifications)
        {
            foreach (var preDocumentModification in _preDocumentModifications)
            {
                await preDocumentModification.RunAsync(session, repositoryDataSource, rtEntities)
                    .ConfigureAwait(false);
            }
        }

        foreach (var rtEntityGrouping in rtEntities.GroupBy(x => x.GetRtCkTypeId()))
        {
            if (string.IsNullOrWhiteSpace(rtEntityGrouping.Key.FullName))
            {
                throw RuntimeRepositoryException.CkTypeIdMissingForType(typeof(RtEntity));
            }

            var ckTypeId = rtEntityGrouping.Key;

            var ckTypeGraph = ckCacheService.GetRtCkType(repositoryDataSource.TenantId, ckTypeId);

            // AB#5532: Secret write rules before anything is written (see ApplySecretWriteRules).
            ApplySecretWriteRules(repositoryDataSource.TenantId, ckCacheService, ckTypeGraph, rtEntityGrouping.ToList(),
                SecretWriteOperation.Insert, null);

            await HandleUploadLinkedBinary(session, repositoryDataSource, ckTypeGraph, rtEntityGrouping.ToList())
                .ConfigureAwait(false);

            var rtCollection = repositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);
            if (options.UseBulkMode)
            {
                await rtCollection.BulkImportAsync(session, rtEntityGrouping,
                    new BulkOperationOptions { InsertStrategy = options.BulkInsertStrategy }).ConfigureAwait(false);
            }
            else
            {
                await rtCollection.InsertManyAsync(session, rtEntityGrouping).ConfigureAwait(false);
            }
        }
    }

    private async Task ReplaceRtEntities(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IReadOnlyDictionary<RtEntityId, RtEntity> rtEntities,
        IReadOnlyDictionary<RtEntityId, ulong> expectedRtVersions, BulkRtMutationOptions options)
    {
        // AB#6209: the target key decides which document a replace writes, never the payload. Its RtId and CkTypeId go
        // into the payload BEFORE the pre-document modifications run: a payload with an empty or another RtId would
        // otherwise look like a new entity to them (the AutoIncrement modifier would take a new number and overwrite
        // the stored one).
        foreach (var (rtEntityId, rtEntity) in rtEntities)
        {
            rtEntity.RtId = rtEntityId.RtId;
            rtEntity.CkTypeId = rtEntityId.CkTypeId;
        }

        if (!options.DisablePreDocumentModifications)
        {
            foreach (var preDocumentModification in _preDocumentModifications)
            {
                await preDocumentModification.RunAsync(session, repositoryDataSource, rtEntities.Values)
                    .ConfigureAwait(false);
            }
        }

        foreach (var rtEntityGrouping in rtEntities.GroupBy(x => x.Key.CkTypeId))
        {
            if (string.IsNullOrWhiteSpace(rtEntityGrouping.Key.FullName))
            {
                throw RuntimeRepositoryException.CkTypeIdMissingForType(typeof(RtEntity));
            }

            await ReplaceRtEntitiesByCkId(session, repositoryDataSource, ckCacheService,
                rtEntityGrouping.Key, rtEntityGrouping, expectedRtVersions, options).ConfigureAwait(false);
        }
    }

    private async Task UpdateRtEntities(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IReadOnlyDictionary<RtEntityId, RtEntity> rtEntities,
        IReadOnlyDictionary<RtEntityId, AttributeNewerThanGuard> updateGuards,
        IReadOnlyDictionary<RtEntityId, IReadOnlyList<RtRecordArrayItemUpdate>> recordArrayItemUpdates,
        IReadOnlyDictionary<RtEntityId, ulong> expectedRtVersions,
        OperationResult callerResult, HashSet<RtEntityId> skippedUpdates)
    {
        foreach (var rtEntityGrouping in rtEntities.GroupBy(x => x.Key.CkTypeId))
        {
            if (string.IsNullOrWhiteSpace(rtEntityGrouping.Key.FullName))
            {
                throw RuntimeRepositoryException.CkTypeIdMissingForType(typeof(RtEntity));
            }

            await UpdateRtEntitiesByCkId(session, repositoryDataSource, ckCacheService,
                rtEntityGrouping.Key, rtEntityGrouping, updateGuards, recordArrayItemUpdates, expectedRtVersions,
                callerResult, skippedUpdates)
                .ConfigureAwait(false);
        }
    }

    private async Task UpdateRtEntitiesByCkId(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        RtCkId<CkTypeId> ckTypeId, IGrouping<RtCkId<CkTypeId>, KeyValuePair<RtEntityId, RtEntity>> rtEntityGrouping,
        IReadOnlyDictionary<RtEntityId, AttributeNewerThanGuard> updateGuards,
        IReadOnlyDictionary<RtEntityId, IReadOnlyList<RtRecordArrayItemUpdate>> recordArrayItemUpdates,
        IReadOnlyDictionary<RtEntityId, ulong> expectedRtVersions,
        OperationResult callerResult, HashSet<RtEntityId> skippedUpdates)
    {
        var ckTypeGraph = ckCacheService.GetRtCkType(repositoryDataSource.TenantId, ckTypeId);
        var collection = repositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);

        foreach (var keyValuePair in rtEntityGrouping)
        {
            keyValuePair.Value.RtId = keyValuePair.Key.RtId;
            keyValuePair.Value.CkTypeId = keyValuePair.Key.CkTypeId;
            keyValuePair.Value.RtChangedDateTime = DateTime.UtcNow;
        }

        var rtEntities = rtEntityGrouping.Select(x => x.Value).ToList();

        // AB#5532: Secret write rules. An update only needs the stored entities when it rewrites a
        // record attribute containing secrets (carry-over by record key).
        if (secretWriteNormalizer.HasSecretAttributes(ckCacheService, repositoryDataSource.TenantId, ckTypeGraph))
        {
            var needStored = rtEntities.Where(e => secretWriteNormalizer.NeedsStoredEntity(ckCacheService,
                repositoryDataSource.TenantId, ckTypeGraph, e, SecretWriteOperation.Update)).ToList();
            var storedById = needStored.Count == 0
                ? new Dictionary<OctoObjectId, RtEntity>()
                : await ReadStoredEntitiesAsync(session, collection, needStored).ConfigureAwait(false);
            ApplySecretWriteRules(repositoryDataSource.TenantId, ckCacheService, ckTypeGraph, rtEntities,
                SecretWriteOperation.Update, storedById);
        }

        // AB#6248: a guard that does not match skips the entity write without an error, so the entity would keep
        // the old BinaryId while the bytes behind it are replaced/deleted. Refuse the combination up front, before
        // any byte is touched.
        foreach (var ckTypeAttributeGraph in ckTypeGraph.AllAttributes.Values.Where(a =>
                     a.ValueType == AttributeValueTypesDto.BinaryLinked))
        {
            foreach (var rtEntity in rtEntities)
            {
                if (updateGuards.ContainsKey(rtEntity.ToRtEntityId()) &&
                    rtEntity.GetAttributeLinkedBinaryValueOrDefault(ckTypeAttributeGraph.AttributeName) != null)
                {
                    throw RuntimeRepositoryException.GuardedUpdateWithLinkedBinary(rtEntity.ToRtEntityId(),
                        ckTypeAttributeGraph.AttributeName);
                }

                // AB#7769: same reason for an expected version - a conflict skips the entity write after the bytes
                // were stored.
                if (expectedRtVersions.ContainsKey(rtEntity.ToRtEntityId()) &&
                    rtEntity.GetAttributeLinkedBinaryValueOrDefault(ckTypeAttributeGraph.AttributeName) != null)
                {
                    throw RuntimeRepositoryException.ExpectedRtVersionWithLinkedBinary(rtEntity.ToRtEntityId(),
                        ckTypeAttributeGraph.AttributeName);
                }
            }
        }

        foreach (var ckTypeAttributeGraph in ckTypeGraph.AllAttributes.Values.Where(a =>
                     a.ValueType == AttributeValueTypesDto.BinaryLinked))
        {
            foreach (var rtEntity in rtEntities)
            {
                var entityBinaryInfo =
                    rtEntity.GetAttributeLinkedBinaryValueOrDefault(ckTypeAttributeGraph.AttributeName);
                if (entityBinaryInfo != null)
                {
                    if (entityBinaryInfo.Stream == null)
                    {
                        throw RuntimeRepositoryException.StreamDataIsMissing(rtEntity.ToRtEntityId());
                    }

                    entityBinaryInfo.Size = entityBinaryInfo.Stream.Length;

                    if (entityBinaryInfo.BinaryId == null)
                    {
                        var binaryId = await repositoryDataSource.BinaryDataSource
                            .UploadFileSystemBinaryAsync(session, rtEntity.ToRtEntityId(), entityBinaryInfo.Filename,
                                entityBinaryInfo.ContentType, entityBinaryInfo.Stream, CancellationToken.None)
                            .ConfigureAwait(false);
                        entityBinaryInfo.BinaryId = binaryId;
                    }
                    else
                    {
                        // AB#6248: the data source may store the new bytes under a new (staging) id so that the old
                        // bytes survive until the commit. The id it returns is what the entity must reference, and it
                        // is written here, before the entity write and therefore inside the same transaction.
                        var replacedBinaryId = await repositoryDataSource.BinaryDataSource
                            .ReplaceFileSystemBinaryAsync(session, rtEntity.ToRtEntityId(), entityBinaryInfo.BinaryId.Value,
                                entityBinaryInfo.Filename, entityBinaryInfo.ContentType, entityBinaryInfo.Stream,
                                CancellationToken.None)
                            .ConfigureAwait(false);
                        entityBinaryInfo.BinaryId = replacedBinaryId;
                    }
                }
            }
        }

        await RecomputeDisplayFieldsForUpdatesAsync(session, collection, ckTypeGraph, rtEntities)
            .ConfigureAwait(false);

        // Guarded updates are applied one-by-one with the optimistic-concurrency filter; the
        // write may be a no-op if the guard does not match (stale-write protection — see
        // AttributeNewerThanGuard). Unguarded entities still go through the batch path.
        var unguardedEntities = new List<RtEntity>();
        foreach (var keyValuePair in rtEntityGrouping)
        {
            if (recordArrayItemUpdates.TryGetValue(keyValuePair.Key, out var itemUpdates))
            {
                // AB#7445: regular attribute updates and the item updates go out as ONE atomic statement; the stored
                // entity is not read. Without regular attributes the write is skipped when no item matches (no
                // version bump) and reported as a warning, as UpdateRecordArrayItem skips a missing item.
                var requireItemMatch = keyValuePair.Value.Attributes.Count == 0;
                var written = await collection
                    .UpdateOneWithRecordArrayItemsAsync(session, keyValuePair.Value, itemUpdates, requireItemMatch)
                    .ConfigureAwait(false);
                if (!written)
                {
                    skippedUpdates.Add(keyValuePair.Key);
                    callerResult.AddMessage(MessageCodes.RecordArrayItemNotMatched(
                        null, repositoryDataSource.TenantId, keyValuePair.Key.CkTypeId, keyValuePair.Key.RtId,
                        string.Join(", ", itemUpdates.Select(u => u.AttributeName).Distinct())));
                }
            }
            else if (updateGuards.TryGetValue(keyValuePair.Key, out var guard))
            {
                if (!await collection.UpdateOneIfGuardMatchesAsync(session, keyValuePair.Value, guard)
                        .ConfigureAwait(false))
                {
                    skippedUpdates.Add(keyValuePair.Key);
                }
            }
            else if (expectedRtVersions.TryGetValue(keyValuePair.Key, out var expectedRtVersion))
            {
                // AB#7769: optimistic concurrency on rtVersion; a mismatch is an error, never a silent skip.
                if (!await collection
                        .UpdateOneIfVersionMatchesAsync(session, keyValuePair.Value, expectedRtVersion)
                        .ConfigureAwait(false))
                {
                    throw new RtVersionConflictException(keyValuePair.Key, expectedRtVersion);
                }
            }
            else
            {
                unguardedEntities.Add(keyValuePair.Value);
            }
        }

        if (unguardedEntities.Count > 0)
        {
            await collection.UpdateOneAsync(session, unguardedEntities).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Smart recompute of the display fields on partial updates (AB#4811): when an update
    ///     touches an attribute referenced by the type's effective display rules, the stored
    ///     entities are re-read once per batch and the rules are re-evaluated against stored +
    ///     updated attributes (see <see cref="DisplayFieldUpdateRecompute" />). Updates not
    ///     touching referenced attributes cause no extra read.
    /// </summary>
    private static async Task RecomputeDisplayFieldsForUpdatesAsync(IOctoSession session,
        IDataSourceCollection<OctoObjectId, RtEntity> collection, CkTypeGraph ckTypeGraph,
        IReadOnlyList<RtEntity> rtEntities)
    {
        var nameParseResult = DisplayFieldUpdateRecompute.GetValidParseResult(ckTypeGraph.DisplayNameRule);
        var descriptionParseResult =
            DisplayFieldUpdateRecompute.GetValidParseResult(ckTypeGraph.DisplayDescriptionRule);
        if (nameParseResult == null && descriptionParseResult == null)
        {
            return;
        }

        var referencedRootAttributes =
            DisplayFieldUpdateRecompute.GetReferencedRootAttributes(nameParseResult, descriptionParseResult);
        var affectedEntities = rtEntities
            .Where(e => DisplayFieldUpdateRecompute.TouchesReferencedAttributes(e, referencedRootAttributes))
            .ToList();
        if (affectedEntities.Count == 0)
        {
            return;
        }

        var rtIds = affectedEntities.Select(e => e.RtId).ToList();
        var storedEntities = await collection.FindManyAsync(session, f => rtIds.Contains(f.RtId))
            .ConfigureAwait(false);
        var storedEntitiesById = storedEntities.ToDictionary(e => e.RtId);

        foreach (var partialEntity in affectedEntities)
        {
            if (!storedEntitiesById.TryGetValue(partialEntity.RtId, out var storedEntity))
            {
                // Missing entity surfaces as MatchedCount=0 in the update itself
                continue;
            }

            DisplayFieldUpdateRecompute.Recompute(nameParseResult, descriptionParseResult, partialEntity,
                storedEntity);
        }
    }

    private async Task ReplaceRtEntitiesByCkId(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        RtCkId<CkTypeId> ckTypeId, IGrouping<RtCkId<CkTypeId>, KeyValuePair<RtEntityId, RtEntity>> rtEntityGrouping,
        IReadOnlyDictionary<RtEntityId, ulong> expectedRtVersions,
        BulkRtMutationOptions options)
    {
        var ckTypeGraph = ckCacheService.GetRtCkType(repositoryDataSource.TenantId, ckTypeId);
        var collection = repositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);

        // RtId and CkTypeId of the target key are already in the payload (ReplaceRtEntities, AB#6209).
        foreach (var keyValuePair in rtEntityGrouping)
        {
            keyValuePair.Value.RtChangedDateTime = DateTime.UtcNow;
        }

        var rtEntities = rtEntityGrouping.Select(x => x.Value).ToList();

        // One read of the stored documents serves both the creator preservation and the Secret
        // carry-over (AB#5532). The Secret rules run BEFORE anything is deleted or written: a replace
        // that would leave a required secret without a value is rejected without side effects.
        var storedById = await ReadStoredEntitiesAsync(session, collection, rtEntities).ConfigureAwait(false);
        ApplySecretWriteRules(repositoryDataSource.TenantId, ckCacheService, ckTypeGraph, rtEntities,
            SecretWriteOperation.Replace, storedById);

        // AB#7769: an expected rtVersion is checked against the stored read first, so that a replace that is bound to
        // conflict neither deletes nor uploads linked binaries. The write below repeats the check atomically
        // (filter on the version); this early check only narrows the window.
        var versionedReplaces = new List<(RtEntity Entity, ulong Expected)>();
        foreach (var keyValuePair in rtEntityGrouping)
        {
            if (!expectedRtVersions.TryGetValue(keyValuePair.Key, out var expected))
            {
                continue;
            }

            if (storedById.TryGetValue(keyValuePair.Key.RtId, out var storedForVersion) &&
                storedForVersion.RtVersion != expected)
            {
                throw new RtVersionConflictException(keyValuePair.Key, expected);
            }

            versionedReplaces.Add((keyValuePair.Value, expected));
        }

        foreach (var keyValuePair in rtEntityGrouping)
        {
            // We need to delete the binary data from the file system if it is a linked binary
            await HandleDeleteLinkedBinary(session, repositoryDataSource, ckTypeGraph, keyValuePair.Key)
                .ConfigureAwait(false);
        }

        PreserveCreatedByForReplaces(session, storedById, rtEntities);

        // Upload the new linked binary data
        await HandleUploadLinkedBinary(session, repositoryDataSource, ckTypeGraph, rtEntities).ConfigureAwait(false);

        // AB#7769: replaces with an expected version are written one by one with the version filter (the new version
        // is expected + 1); they never go through the bulk upsert, which cannot compare a version.
        var versionedIds = versionedReplaces.Select(v => v.Entity.RtId).ToHashSet();
        var unversionedEntities = versionedIds.Count == 0
            ? rtEntities
            : rtEntities.Where(e => !versionedIds.Contains(e.RtId)).ToList();

        if (unversionedEntities.Count > 0)
        {
            if (options.UseBulkMode)
            {
                // For replace operations, always use Upsert strategy to ensure existing entities are updated
                await collection.BulkImportAsync(session, unversionedEntities,
                    new BulkOperationOptions { InsertStrategy = BulkInsertStrategies.Upsert }).ConfigureAwait(false);
            }
            else
            {
                await collection.ReplaceManyAsync(session, unversionedEntities).ConfigureAwait(false);
            }
        }

        foreach (var (entity, expected) in versionedReplaces)
        {
            entity.RtVersion = expected + 1;
            bool replaced;
            try
            {
                replaced = await collection.ReplaceByIdIfVersionMatchesAsync(session, entity.RtId, entity, expected)
                    .ConfigureAwait(false);
            }
            catch
            {
                entity.RtVersion = expected;
                throw;
            }

            if (!replaced)
            {
                entity.RtVersion = expected;
                throw new RtVersionConflictException(entity.ToRtEntityId(), expected);
            }
        }
    }

    /// <summary>
    ///     A replace rewrites the whole document, so an incoming entity without <see cref="RtEntity.RtCreatedBy" />
    ///     would erase the stored creator. The stored value always wins; a replace that creates a new document
    ///     stamps like an insert.
    /// </summary>
    private static void PreserveCreatedByForReplaces(IOctoSession session,
        IReadOnlyDictionary<OctoObjectId, RtEntity> storedById, IReadOnlyList<RtEntity> rtEntities)
    {
        var securityContext = session.GetSecurityContext();
        foreach (var rtEntity in rtEntities)
        {
            if (storedById.TryGetValue(rtEntity.RtId, out var stored))
            {
                rtEntity.RtCreatedBy = stored.RtCreatedBy;
            }
            else if (!securityContext.IsSystem)
            {
                rtEntity.RtCreatedBy = securityContext.SubjectId;
            }
        }
    }

    private async Task DeleteRtEntityAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        IReadOnlyList<RtEntityId> rtEntityIds, BulkRtMutationOptions options)
    {
        foreach (var rtEntityGrouping in rtEntityIds.GroupBy(x => x.CkTypeId))
        {
            if (string.IsNullOrWhiteSpace(rtEntityGrouping.Key.FullName))
            {
                throw RuntimeRepositoryException.CkTypeIdMissingForType(typeof(RtEntity));
            }

            await DeleteRtEntityAsync<RtEntity>(session, repositoryDataSource, ckCacheService, rtEntityGrouping.Key,
                    rtEntityGrouping, options)
                .ConfigureAwait(false);
        }
    }

    private async Task DeleteRtEntityAsync<TEntity>(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService,
        RtCkId<CkTypeId> ckTypeId, IEnumerable<RtEntityId> rtEntityIds, BulkRtMutationOptions options)
        where TEntity : RtEntity, new()
    {
        var ckTypeGraph = ckCacheService.GetRtCkType(repositoryDataSource.TenantId, ckTypeId);
        var collection = repositoryDataSource.GetRtCollection<TEntity>(ckTypeGraph);

        if (options.DeleteStrategy == DeleteStrategies.Archive)
        {
            // Archive sets the state of the entity only. Its associations are not archived but removed after this
            // step, for both strategies: ApplyRtAssociationChangesAsync deletes the ones the graph rule engine
            // collected and then every association still stored for a deleted entity (AB#10866).
            List<TEntity> updatedEntities = new List<TEntity>();
            foreach (var rtEntityId in rtEntityIds)
            {
                updatedEntities.Add(new TEntity
                {
                    RtId = rtEntityId.RtId,
                    CkTypeId = ckTypeId,
                    RtChangedDateTime = DateTime.UtcNow,
                    RtArchivedDateTime = DateTime.UtcNow,
                    RtState = RtState.Archived
                });
            }

            await collection.UpdateOneAsync(session, updatedEntities).ConfigureAwait(false);
        }
        else
        {
            foreach (var rtEntityId in rtEntityIds.AsParallel())
            {
                // Delete the entity from the database
                await collection.DeleteOneAsync(session, rtEntityId.RtId).ConfigureAwait(false);
                // We need to delete the binary data from the file system if it is a linked binary
                await HandleDeleteLinkedBinary(session, repositoryDataSource, ckTypeGraph, rtEntityId)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task ApplyRtAssociationChangesAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        GraphRuleEngineResult graphRuleEngineResult, IReadOnlyList<RtEntityId> deletedEntityIds)
    {
        if (graphRuleEngineResult.RtAssociationsToDelete.Any())
        {
            await DeleteRtAssociationsAsync(session, repositoryDataSource, graphRuleEngineResult.RtAssociationsToDelete)
                .ConfigureAwait(false);
        }

        await DeleteRemainingAssociationsOfDeletedEntitiesAsync(session, repositoryDataSource, deletedEntityIds)
            .ConfigureAwait(false);

        if (graphRuleEngineResult.RtAssociationsToCreate.Any())
        {
            await InsertRtAssociationsAsync(session, repositoryDataSource, graphRuleEngineResult.RtAssociationsToCreate)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     AB#10866: removes every association still stored with a deleted entity (Archive or Erase) as origin or
    ///     target. The graph rule engine reads the associations of a deleted entity before the write; one another
    ///     writer stores after that read is not in its list and would stay active, pointing at an archived (or erased)
    ///     entity and still counting for role and data-permission evaluation. Runs after the delete of the collected
    ///     associations (that delete fails when one of its ids is already gone) and before the inserts of the batch.
    /// </summary>
    private static async Task DeleteRemainingAssociationsOfDeletedEntitiesAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource, IReadOnlyList<RtEntityId> deletedEntityIds)
    {
        foreach (var deletedEntityId in deletedEntityIds)
        {
            var ckTypeId = deletedEntityId.CkTypeId;
            var rtId = deletedEntityId.RtId;
            await repositoryDataSource.RtAssociations.DeleteManyAsync(session,
                a => (a.OriginCkTypeId == ckTypeId && a.OriginRtId == rtId) ||
                     (a.TargetCkTypeId == ckTypeId && a.TargetRtId == rtId)).ConfigureAwait(false);
        }
    }

    private async Task InsertRtAssociationsAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IEnumerable<RtAssociation> rtAssociations)
    {
        await repositoryDataSource.RtAssociations.InsertManyAsync(session, rtAssociations).ConfigureAwait(false);
    }

    private async Task DeleteRtAssociationsAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IEnumerable<RtAssociation> rtAssociations)
    {
        await repositoryDataSource.RtAssociations.DeleteOneAsync(session, rtAssociations.Select(x => x.AssociationId))
            .ConfigureAwait(false);
    }

    #region Secret attributes

    /// <summary>
    ///     Reads the stored documents of the given entities once (by rtId).
    /// </summary>
    private static async Task<Dictionary<OctoObjectId, RtEntity>> ReadStoredEntitiesAsync(IOctoSession session,
        IDataSourceCollection<OctoObjectId, RtEntity> collection, IReadOnlyList<RtEntity> rtEntities)
    {
        var rtIds = rtEntities.Select(e => e.RtId).ToList();
        var storedEntities = await collection.FindManyAsync(session, f => rtIds.Contains(f.RtId))
            .ConfigureAwait(false);
        var storedById = new Dictionary<OctoObjectId, RtEntity>();
        foreach (var stored in storedEntities)
        {
            storedById.TryAdd(stored.RtId, stored);
        }

        return storedById;
    }

    /// <summary>
    ///     AB#5532 (concept §3.6, §4.6): runs every Secret attribute - and every Secret sub-attribute of a
    ///     (nested) record - through the Secret write step, unconditionally, like the linked-binary
    ///     handling. After it no plaintext is left in a Secret slot. A required secret that ends up
    ///     without a value (e.g. a replace with nothing to carry over) rejects the whole batch; the
    ///     message names the attribute, never the value.
    /// </summary>
    private void ApplySecretWriteRules(string tenantId, ICkCacheService ckCacheService, CkTypeGraph ckTypeGraph,
        IReadOnlyList<RtEntity> rtEntities, SecretWriteOperation operation,
        IReadOnlyDictionary<OctoObjectId, RtEntity>? storedById)
    {
        if (!secretWriteNormalizer.HasSecretAttributes(ckCacheService, tenantId, ckTypeGraph))
        {
            return;
        }

        var operationResult = new OperationResult();
        foreach (var rtEntity in rtEntities)
        {
            RtEntity? stored = null;
            storedById?.TryGetValue(rtEntity.RtId, out stored);
            var result = secretWriteNormalizer.Normalize(ckCacheService, tenantId, ckTypeGraph, rtEntity, operation,
                stored);
            foreach (var attributePath in result.MissingRequiredAttributes)
            {
                operationResult.AddMessage(MessageCodes.MandatorySecretMissing(null, tenantId, attributePath,
                    rtEntity.CkTypeId ?? ckTypeGraph.CkTypeId.ToRtCkId(), rtEntity.RtId));
            }
        }

        RuntimeRepositoryException.ThrowIfOperationResultError(operationResult);
    }

    #endregion Secret attributes

    #region Linked Binary

    private static async Task HandleDeleteLinkedBinary(IOctoSession session,
        IRepositoryDataSource repositoryDataSource, CkTypeGraph ckTypeGraph, RtEntityId rtEntityId)
    {
        if (ckTypeGraph.AllAttributes.Values.Any(x => x.ValueType == AttributeValueTypesDto.BinaryLinked))
        {
            await repositoryDataSource.BinaryDataSource.DeleteAllFileSystemBinariesAsync(session, rtEntityId,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task HandleUploadLinkedBinary(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        CkTypeGraph ckTypeGraph, IReadOnlyList<RtEntity> rtEntities)
    {
        foreach (var ckTypeAttributeGraph in ckTypeGraph.AllAttributes.Values.Where(a =>
                     a.ValueType == AttributeValueTypesDto.BinaryLinked))
        {
            foreach (var rtEntity in rtEntities)
            {
                var entityBinaryInfo =
                    rtEntity.GetAttributeLinkedBinaryValueOrDefault(ckTypeAttributeGraph.AttributeName);
                if (entityBinaryInfo != null)
                {
                    if (entityBinaryInfo.Stream == null)
                    {
                        throw RuntimeRepositoryException.StreamDataIsMissing(rtEntity.ToRtEntityId());
                    }

                    entityBinaryInfo.Size = entityBinaryInfo.Stream.Length;

                    var binaryId = await repositoryDataSource.BinaryDataSource
                        .UploadFileSystemBinaryAsync(session, rtEntity.ToRtEntityId(), entityBinaryInfo.Filename,
                            entityBinaryInfo.ContentType, entityBinaryInfo.Stream, CancellationToken.None)
                        .ConfigureAwait(false);
                    entityBinaryInfo.BinaryId = binaryId;
                }
            }
        }
    }

    #endregion Linked Binary
}