using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.RuleEngine;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Messages;
using Meshmakers.Octo.Runtime.Engine.Security;

namespace Meshmakers.Octo.Runtime.Engine.RuleEngine;

/// <summary>
///     Implementation of the runtime graph validation engine
/// </summary>
internal class GraphRuleEngine(ICkCacheService ckCache) : IGraphRuleEngine
{
    public async Task<GraphRuleEngineResult> ValidateAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        return await ValidateAsync(session, repositoryDataSource, entityUpdateInfoList,
                new List<AssociationUpdateInfo>(),
                originFileResolver, operationResult)
            .ConfigureAwait(false);
    }


    public async Task<GraphRuleEngineResult> ValidateAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var graphValidationResult = new GraphRuleEngineResult();

        var validatedAssociationUpdateInfoList = new List<AssociationUpdateInfo>();
        // A batch that names the same create or delete twice is applied once: a create stores one copy, and the
        // cardinality checks count it once.
        var seenUpdates =
            new HashSet<(RtEntityId Origin, RtEntityId Target, RtCkId<CkAssociationRoleId> RoleId,
                AssociationModOptionsDto ModOption)>();
        foreach (var associationUpdateInfo in associationUpdateInfoList)
        {
            var associationRole =
                ckCache.GetRtCkAssociationRole(repositoryDataSource.TenantId, associationUpdateInfo.RoleId);
            var roleId = associationRole.CkRoleId.ToRtCkId();
            if (!seenUpdates.Add((associationUpdateInfo.Origin, associationUpdateInfo.Target, roleId,
                    associationUpdateInfo.ModOption)))
            {
                continue;
            }

            validatedAssociationUpdateInfoList.Add(new AssociationUpdateInfo(associationUpdateInfo.Origin,
                associationUpdateInfo.Target, roleId, associationUpdateInfo.ModOption));
        }

        // Validate if the associations are valid to be added/deleted based on the current database content
        var createAssociations =
            validatedAssociationUpdateInfoList.Where(x => x.ModOption == AssociationModOptionsDto.Create);
        var deleteAssociations =
            validatedAssociationUpdateInfoList.Where(x => x.ModOption == AssociationModOptionsDto.Delete);

        // Checks if assoc already exists in the repository
        await ValidateAssociationsToCreate(session, repositoryDataSource, createAssociations.ToList(),
                graphValidationResult,
                originFileResolver,
                operationResult)
            .ConfigureAwait(false);

        // Checks if assoc exists in the repository, if not, it cannot be deleted...
        await ValidateAssociationsToDelete(session, repositoryDataSource, deleteAssociations, graphValidationResult,
                originFileResolver,
                operationResult)
            .ConfigureAwait(false);

        // Validate the consistency of the construction kit model
        await ValidateCkModel(session, repositoryDataSource, graphValidationResult, entityUpdateInfoList,
            validatedAssociationUpdateInfoList,
            originFileResolver, operationResult).ConfigureAwait(false);

        return graphValidationResult;
    }

    // ReSharper disable once UnusedMember.Global
    public async Task<GraphRuleEngineResult> ValidateAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        return await ValidateAsync(session, repositoryDataSource, new List<IEntityUpdateInfo<RtEntity>>(),
            associationUpdateInfoList,
            originFileResolver, operationResult).ConfigureAwait(false);
    }

    private async Task ValidateCkModel(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        GraphRuleEngineResult graphRuleEngineResult,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        Dictionary<RtEntityId, RtEntity> originEntities = await GetEntitiesAsync(session, repositoryDataSource,
                entityUpdateInfoList,
                associationUpdateInfoList.Select(a => a.Origin).Distinct(), originFileResolver, operationResult)
            .ConfigureAwait(false);
        Dictionary<RtEntityId, RtEntity> targetEntities = await GetEntitiesAsync(session, repositoryDataSource,
                entityUpdateInfoList,
                associationUpdateInfoList.Select(a => a.Target).Distinct(), originFileResolver, operationResult)
            .ConfigureAwait(false);

        await ValidateOrigin(session, repositoryDataSource, associationUpdateInfoList, originEntities, targetEntities,
                originFileResolver, entityUpdateInfoList, graphRuleEngineResult,
                operationResult)
            .ConfigureAwait(false);
        await ValidateTarget(session, repositoryDataSource, associationUpdateInfoList, originEntities, targetEntities,
                originFileResolver, entityUpdateInfoList, graphRuleEngineResult,
                operationResult)
            .ConfigureAwait(false);

        // Ensure that all mandatory associations with multiplicity of One exist when creating an entity
        foreach (var entityUpdateInfo in entityUpdateInfoList.Where(x => x.ModOption == EntityModOptions.Insert))
        {
            var ckTypeGraph = ckCache.GetRtCkType(repositoryDataSource.TenantId, entityUpdateInfo.CkTypeId);

            var inputAssociationGraphs =
                ckTypeGraph.Associations.Out.All.Where(a =>
                    a.Multiplicity == MultiplicitiesDto.One).GroupBy(x => x.CkRoleId.ToRtCkId());
            foreach (var inputAssociationGraphGrouping in inputAssociationGraphs)
            {
                if (!associationUpdateInfoList.Any(x =>
                        x.ModOption == AssociationModOptionsDto.Create &&
                        x.RoleId == inputAssociationGraphGrouping.Key))
                {
                    operationResult.AddMessage(MessageCodes.AssociationCardinalityViolationOnCreate(
                        originFileResolver.Resolve(repositoryDataSource.TenantId),
                        repositoryDataSource.TenantId,
                        entityUpdateInfo.CkTypeId, inputAssociationGraphGrouping.Key,
                        MultiplicitiesDto.One));
                }
            }
        }

        // Delete all corresponding associations if an entity is deleted — batch query all delete entities at once
        var deleteEntityIds = entityUpdateInfoList
            .Where(x => x.ModOption == EntityModOptions.Delete)
            .Select(x => new RtEntityId(x.CkTypeId,
                x.RtId ?? throw PersistenceException.RtIdNotSet()))
            .ToList();

        if (deleteEntityIds.Count > 0)
        {
            var result = await repositoryDataSource.GetRtAssociationsAsync(session,
                deleteEntityIds, RtAssociationExtendedQueryOptions.Create(GraphDirections.Any)).ConfigureAwait(false);
            foreach (var rtEntityId in deleteEntityIds)
            {
                if (result.TryGetValue(rtEntityId, out var value))
                {
                    graphRuleEngineResult.RtAssociationsToDelete.AddRange(value.Items);
                }
            }
        }
    }

    private async Task ValidateTarget(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        Dictionary<RtEntityId, RtEntity> originEntities, Dictionary<RtEntityId, RtEntity> targetEntities,
        IOriginFileResolver originFileResolver, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        GraphRuleEngineResult graphRuleEngineResult, OperationResult operationResult)
    {
        // Get the current multiplicity of the associations
        var targetRoles = associationUpdateInfoList.Select(s => Tuple.Create(s.Target, s.RoleId)).Distinct();
        var rtEntityRoleIdDirectionPairs = targetRoles.Select(a =>
            new RtEntityRoleIdDirectionPair(a.Item1, a.Item2, GraphDirections.Inbound));
        var storedTargetAssociationList = await repositoryDataSource.GetRtAssociationsMultiplicityAsync(
            session, rtEntityRoleIdDirectionPairs).ConfigureAwait(false);
        var storedTargetAssociations = storedTargetAssociationList.ToDictionary(a =>
                new Tuple<RtEntityId, RtCkId<CkAssociationRoleId>>(a.Pair.RtEntityId, a.Pair.CkRoleId),
            v => v.CurrentMultiplicity);

        // Note: .AsParallel() intentionally removed — these loops operate on in-memory data only,
        // and .AsParallel() adds thread pool overhead without benefit for non-CPU-bound work.
        foreach (var targetEntity in targetEntities)
        {
            var targetCkTypeGraph = ckCache.GetRtCkType(repositoryDataSource.TenantId, targetEntity.Key.CkTypeId);

            foreach (var associationUpdateInfosByRoleId in associationUpdateInfoList
                         .Where(a => a.Target == targetEntity.Key)
                         .GroupBy(a => a.RoleId))
            {
                var inboundTypeAssociationGraphs =
                    targetCkTypeGraph.Associations.In.All.Where(a =>
                        a.CkRoleId.ToRtCkId() == associationUpdateInfosByRoleId.Key).ToArray();
                if (!inboundTypeAssociationGraphs.Any())
                {
                    operationResult.AddMessage(MessageCodes.OutboundAssociationNotAllowedForCkType(
                        originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                        targetEntity.Key.CkTypeId, targetEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                        targetCkTypeGraph.CkTypeId));
                    continue;
                }

                var multiplicity = inboundTypeAssociationGraphs.First().Multiplicity;

                var originCkTypeGraphs = inboundTypeAssociationGraphs.Select(ckType =>
                    ckCache.GetCkType(repositoryDataSource.TenantId, ckType.OriginCkTypeId)).ToArray();

                List<CkId<CkTypeId>> originCkTypeGraphList = [];
                originCkTypeGraphList.AddRange(originCkTypeGraphs.Select(x => x.CkTypeId));
                originCkTypeGraphList.AddRange(
                    originCkTypeGraphs.SelectMany(x => x.DerivedTypes.Select(y => y.InheritorCkTypeId)));

                foreach (var associationUpdateInfo in associationUpdateInfosByRoleId)
                {
                    if (originEntities.TryGetValue(associationUpdateInfo.Origin, out var originEntity))
                    {
                        var originTypeGraph =
                            ckCache.GetRtCkType(repositoryDataSource.TenantId, originEntity.GetRtCkTypeId());

                        if (!originCkTypeGraphList.Contains(originTypeGraph.CkTypeId))
                        {
                            operationResult.AddMessage(MessageCodes.AssociationNotAllowed(
                                originFileResolver.Resolve(repositoryDataSource.TenantId),
                                repositoryDataSource.TenantId,
                                targetEntity.Key.CkTypeId, targetEntity.Key.RtId, associationUpdateInfosByRoleId.Key));
                        }
                    }
                }

                var currentMultiplicity = CurrentMultiplicity.Zero;
                if (storedTargetAssociations.TryGetValue(
                        new Tuple<RtEntityId, RtCkId<CkAssociationRoleId>>(targetEntity.Key,
                            associationUpdateInfosByRoleId.Key),
                        out var multiplicityValue))
                {
                    currentMultiplicity = multiplicityValue;
                }

                var createCount =
                    associationUpdateInfosByRoleId.Count(x => x.ModOption == AssociationModOptionsDto.Create);
                var deleteCount =
                    associationUpdateInfosByRoleId.Count(x => x.ModOption == AssociationModOptionsDto.Delete);
                var changeDelta = createCount - deleteCount;

                if (changeDelta < 0)
                {
                    // Check if any of the origin entities being deleted for these associations
                    var isAnyOriginEntityBeingDeleted = associationUpdateInfosByRoleId
                        .Where(a => a.ModOption == AssociationModOptionsDto.Delete)
                        .Any(assoc => entityUpdateInfoList.Any(e =>
                            e.ModOption == EntityModOptions.Delete &&
                            e.RtId == assoc.Origin.RtId));

                    if (!isAnyOriginEntityBeingDeleted &&
                        multiplicity == MultiplicitiesDto.One &&
                        (currentMultiplicity == CurrentMultiplicity.One ||
                         (currentMultiplicity == CurrentMultiplicity.Many && createCount == 0 &&
                          await DeletesEveryStoredCopyAsync(session, repositoryDataSource, targetEntity.Key,
                              associationUpdateInfosByRoleId.Key, GraphDirections.Inbound, graphRuleEngineResult)
                              .ConfigureAwait(false))))
                    {
                        operationResult.AddMessage(MessageCodes.AssociationCardinalityViolationOnDelete(
                            originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                            targetEntity.Key.CkTypeId, targetEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                            MultiplicitiesDto.One));
                    }
                }

                if (changeDelta > 0 &&
                    (multiplicity == MultiplicitiesDto.One ||
                     multiplicity == MultiplicitiesDto.ZeroOrOne))
                {
                    // Validate the RESULTING cardinality after applying the batch, not just the current
                    // DB state. A to-one role must end up with at most one association. This is violated if:
                    //  - one association already exists and we net-add (result >= 2)
                    //  - the state is already corrupt (Many) and we net-add (stays > 1)
                    //  - no association exists yet but the batch creates two or more (result >= 2)
                    if (currentMultiplicity == CurrentMultiplicity.One ||
                        currentMultiplicity == CurrentMultiplicity.Many ||
                        (currentMultiplicity == CurrentMultiplicity.Zero && changeDelta >= 2))
                    {
                        operationResult.AddMessage(MessageCodes.AssociationCardinalityViolationOnModification(
                            originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                            targetEntity.Key.CkTypeId, targetEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                            MultiplicitiesDto.One));
                    }
                }
            }
        }
    }


    private async Task ValidateOrigin(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        Dictionary<RtEntityId, RtEntity> originEntities, Dictionary<RtEntityId, RtEntity> targetEntities,
        IOriginFileResolver originFileResolver, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        GraphRuleEngineResult graphRuleEngineResult, OperationResult operationResult)
    {
        // Get the current multiplicity of the associations
        var originRoles = associationUpdateInfoList.Select(s => Tuple.Create(s.Origin, s.RoleId)).Distinct();
        var rtEntityRoleIdDirectionPairs = originRoles.Select(a =>
            new RtEntityRoleIdDirectionPair(a.Item1, a.Item2, GraphDirections.Outbound));
        var storedOriginAssociationList = await repositoryDataSource.GetRtAssociationsMultiplicityAsync(
            session, rtEntityRoleIdDirectionPairs).ConfigureAwait(false);
        var storedOriginAssociations = storedOriginAssociationList.ToDictionary(a =>
                new Tuple<RtEntityId, RtCkId<CkAssociationRoleId>>(a.Pair.RtEntityId, a.Pair.CkRoleId),
            v => v.CurrentMultiplicity);

        foreach (var originEntity in originEntities)
        {
            var originCkTypeGraph = ckCache.GetRtCkType(repositoryDataSource.TenantId, originEntity.Key.CkTypeId);

            foreach (var associationUpdateInfosByRoleId in associationUpdateInfoList
                         .Where(a => a.Origin == originEntity.Key)
                         .GroupBy(a => a.RoleId))
            {
                var outboundTypeAssociationGraphs =
                    originCkTypeGraph.Associations.Out.All
                        .Where(a => a.CkRoleId.ToRtCkId() == associationUpdateInfosByRoleId.Key)
                        .ToArray();
                if (!outboundTypeAssociationGraphs.Any())
                {
                    operationResult.AddMessage(MessageCodes.InboundAssociationNotAllowedForCkType(
                        originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                        originEntity.Key.CkTypeId, originEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                        originCkTypeGraph.CkTypeId));
                    continue;
                }

                var multiplicity = outboundTypeAssociationGraphs.First().Multiplicity;

                var targetCkTypeGraphs = outboundTypeAssociationGraphs.Select(g =>
                    ckCache.GetCkType(repositoryDataSource.TenantId, g.TargetCkTypeId)).ToArray();

                List<CkId<CkTypeId>> targetCkTypeGraphList = [];
                targetCkTypeGraphList.AddRange(targetCkTypeGraphs.Select(x => x.CkTypeId));
                targetCkTypeGraphList.AddRange(
                    targetCkTypeGraphs.SelectMany(x => x.DerivedTypes.Select(y => y.InheritorCkTypeId)));

                foreach (var associationUpdateInfo in associationUpdateInfosByRoleId)
                {
                    if (targetEntities.TryGetValue(associationUpdateInfo.Target, out var targetEntity))
                    {
                        var targetTypeGraph =
                            ckCache.GetRtCkType(repositoryDataSource.TenantId, targetEntity.GetRtCkTypeId());

                        if (!targetCkTypeGraphList.Contains(targetTypeGraph.CkTypeId))
                        {
                            operationResult.AddMessage(MessageCodes.OutboundAssociationNotAllowedForCkType(
                                originFileResolver.Resolve(repositoryDataSource.TenantId),
                                repositoryDataSource.TenantId,
                                originEntity.Key.CkTypeId, originEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                                targetTypeGraph.CkTypeId));
                        }
                    }
                }

                var currentMultiplicity = CurrentMultiplicity.Zero;
                if (storedOriginAssociations.TryGetValue(
                        new Tuple<RtEntityId, RtCkId<CkAssociationRoleId>>(originEntity.Key,
                            associationUpdateInfosByRoleId.Key),
                        out var multiplicityValue))
                {
                    currentMultiplicity = multiplicityValue;
                }

                var createCount =
                    associationUpdateInfosByRoleId.Count(x => x.ModOption == AssociationModOptionsDto.Create);
                var deleteCount =
                    associationUpdateInfosByRoleId.Count(x => x.ModOption == AssociationModOptionsDto.Delete);
                var changeDelta = createCount - deleteCount;

                if (changeDelta < 0)
                {
                    // Check if the origin entity is being deleted - if so, don't validate cardinality
                    var isOriginEntityBeingDeleted = entityUpdateInfoList.Any(e =>
                        e.ModOption == EntityModOptions.Delete &&
                        e.RtId == originEntity.Key.RtId);

                    if (!isOriginEntityBeingDeleted &&
                        multiplicity == MultiplicitiesDto.One &&
                        (currentMultiplicity == CurrentMultiplicity.One ||
                         (currentMultiplicity == CurrentMultiplicity.Many && createCount == 0 &&
                          await DeletesEveryStoredCopyAsync(session, repositoryDataSource, originEntity.Key,
                              associationUpdateInfosByRoleId.Key, GraphDirections.Outbound, graphRuleEngineResult)
                              .ConfigureAwait(false))))
                    {
                        operationResult.AddMessage(MessageCodes.AssociationCardinalityViolationOnDelete(
                            originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                            originEntity.Key.CkTypeId, originEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                            MultiplicitiesDto.One));
                    }
                }

                if (changeDelta > 0 &&
                    (multiplicity == MultiplicitiesDto.One ||
                     multiplicity == MultiplicitiesDto.ZeroOrOne))
                {
                    // Validate the RESULTING cardinality after applying the batch, not just the current
                    // DB state. A to-one role must end up with at most one association. This is violated if:
                    //  - one association already exists and we net-add (result >= 2)
                    //  - the state is already corrupt (Many) and we net-add (stays > 1)
                    //  - no association exists yet but the batch creates two or more (result >= 2)
                    if (currentMultiplicity == CurrentMultiplicity.One ||
                        currentMultiplicity == CurrentMultiplicity.Many ||
                        (currentMultiplicity == CurrentMultiplicity.Zero && changeDelta >= 2))
                    {
                        operationResult.AddMessage(MessageCodes.AssociationCardinalityViolationOnModification(
                            originFileResolver.Resolve(repositoryDataSource.TenantId), repositoryDataSource.TenantId,
                            originEntity.Key.CkTypeId, originEntity.Key.RtId, associationUpdateInfosByRoleId.Key,
                            MultiplicitiesDto.One));
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Whether the batch deletes every stored document of a mandatory to-one role of <paramref name="entity" />.
    ///     The stored multiplicity counts documents, so an association stored twice counts as "Many"; deleting all its
    ///     copies must be refused like deleting a single stored one. Only asked for a to-one role whose stored count is
    ///     "Many" (data that is already inconsistent) and whose batch creates no replacement, so the extra read stays off
    ///     the normal write path. The query is unpaged (no skip or take), so it sees every stored copy.
    ///     Fails closed: when the follow-up read finds no stored edge although the count said "Many" (a concurrent
    ///     delete or an inconsistent read), the delete is treated as removing every copy and refused.
    /// </summary>
    private static async Task<bool> DeletesEveryStoredCopyAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource, RtEntityId entity, RtCkId<CkAssociationRoleId> roleId,
        GraphDirections direction, GraphRuleEngineResult graphRuleEngineResult)
    {
        var stored = await repositoryDataSource.GetRtAssociationsAsync(session, [entity],
            RtAssociationExtendedQueryOptions.Create(direction, roleId)).ConfigureAwait(false);
        if (!stored.TryGetValue(entity, out var resultSet) || !resultSet.Items.Any())
        {
            return true;
        }

        var deleted = graphRuleEngineResult.RtAssociationsToDelete.Select(a => a.AssociationId).ToHashSet();
        return resultSet.Items.All(a => deleted.Contains(a.AssociationId));
    }

    /// <summary>
    /// This method validates the associations to be deleted. It checks if the association exists in the database.
    /// </summary>
    private async Task ValidateAssociationsToDelete(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IEnumerable<AssociationUpdateInfo> deleteAssociations, GraphRuleEngineResult graphRuleEngineResult,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var deleteList = deleteAssociations.ToList();
        if (deleteList.Count == 0)
        {
            return;
        }

        // Batch lookup: fetch all associations to delete in a single query
        var pairs = deleteList
            .Select(d => new RtOriginTargetPair(d.Origin, d.Target, d.RoleId))
            .ToList();
        var foundAssociations = await repositoryDataSource.GetRtAssociationsAsync(session, pairs,
            RtAssociationBaseQueryOptions.Create(GraphDirections.Any)).ConfigureAwait(false);

        // Build lookup for matching results back to requests. An association can be stored more than once (written
        // before the store enforced uniqueness): a delete removes every stored copy, otherwise the remaining copy
        // keeps a revoked role or permission effective.
        var foundLookup = new Dictionary<(RtEntityId Origin, RtEntityId Target, RtCkId<CkAssociationRoleId>? RoleId),
            List<RtAssociation>>();
        foreach (var a in foundAssociations)
        {
            var key = (new RtEntityId(a.OriginCkTypeId, a.OriginRtId),
                new RtEntityId(a.TargetCkTypeId, a.TargetRtId),
                a.AssociationRoleId);
            if (!foundLookup.TryGetValue(key, out var copies))
            {
                copies = [];
                foundLookup[key] = copies;
            }

            copies.Add(a);
        }

        // Each stored copy is deleted once, also when two requests resolve to it.
        var scheduled = new HashSet<OctoObjectId>();
        foreach (var d in deleteList)
        {
            var key = (d.Origin, d.Target, d.RoleId);
            if (foundLookup.TryGetValue(key, out var rtAssociations))
            {
                graphRuleEngineResult.RtAssociationsToDelete.AddRange(
                    rtAssociations.Where(a => scheduled.Add(a.AssociationId)));
            }
            else
            {
                operationResult.AddMessage(MessageCodes.AssociationDoesNotExist(
                    originFileResolver.Resolve(repositoryDataSource.TenantId),
                    repositoryDataSource.TenantId, d.RoleId,
                    d.Origin.CkTypeId, d.Origin.RtId, d.Target.CkTypeId, d.Target.RtId));
            }
        }
    }

    /// <summary>
    /// This method validates the associations to be created. It checks if the association already exists in the database.
    /// </summary>
    private async Task ValidateAssociationsToCreate(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        IList<AssociationUpdateInfo> createAssociations, GraphRuleEngineResult graphRuleEngineResult,
        IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var rtOriginTargetPairs = createAssociations.Select(a => new RtOriginTargetPair(
            new RtEntityId(a.Origin.CkTypeId, a.Origin.RtId),
            new RtEntityId(a.Target.CkTypeId, a.Target.RtId),
            a.RoleId)).ToList();

        var rtAssociation = await repositoryDataSource.GetRtAssociationsAsync(session,
            rtOriginTargetPairs, RtAssociationExtendedQueryOptions.Create(GraphDirections.Any)).ConfigureAwait(false);

        // A set, not a dictionary: an association stored more than once must answer AssociationAlreadyExists,
        // not fail with a duplicate key of the lookup.
        var storedPairs = rtAssociation.Select(x => new RtOriginTargetPair(
            new RtEntityId(x.OriginCkTypeId, x.OriginRtId),
            new RtEntityId(x.TargetCkTypeId, x.TargetRtId), x.AssociationRoleId!)).ToHashSet();

        foreach (var associationUpdateInfo in createAssociations)
        {
            var rtOriginTargetPair = new RtOriginTargetPair(
                new RtEntityId(associationUpdateInfo.Origin.CkTypeId, associationUpdateInfo.Origin.RtId),
                new RtEntityId(associationUpdateInfo.Target.CkTypeId, associationUpdateInfo.Target.RtId),
                associationUpdateInfo.RoleId);

            if (storedPairs.Contains(rtOriginTargetPair))
            {
                operationResult.AddMessage(MessageCodes.AssociationAlreadyExists(
                    originFileResolver.Resolve(repositoryDataSource.TenantId),
                    repositoryDataSource.TenantId,
                    associationUpdateInfo.RoleId,
                    rtOriginTargetPair.Origin.CkTypeId, rtOriginTargetPair.Origin.RtId,
                    rtOriginTargetPair.Target.CkTypeId, rtOriginTargetPair.Target.RtId));
                continue;
            }

            graphRuleEngineResult.RtAssociationsToCreate.Add(repositoryDataSource.CreateTransientRtAssociation(
                new RtEntityId(associationUpdateInfo.Origin.CkTypeId, associationUpdateInfo.Origin.RtId),
                associationUpdateInfo.RoleId,
                new RtEntityId(associationUpdateInfo.Target.CkTypeId, associationUpdateInfo.Target.RtId)));
        }
    }


    private async Task<Dictionary<RtEntityId, RtEntity>> GetEntitiesAsync(IOctoSession session,
        IRepositoryDataSource repositoryDataSource,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IEnumerable<RtEntityId> rtEntityIds, IOriginFileResolver originFileResolver, OperationResult operationResult)
    {
        var result = new Dictionary<RtEntityId, RtEntity>();
        var dbRequests = new List<RtEntityId>();

        foreach (var rtEntityId in rtEntityIds)
        {
            var rtEntity = entityUpdateInfoList.Select(x => x.RtEntity)
                .FirstOrDefault(x => x?.RtId == rtEntityId.RtId);
            if (rtEntity != null)
            {
                result.Add(rtEntityId, rtEntity);
                continue;
            }

            dbRequests.Add(rtEntityId);
        }

        if (dbRequests.Count == 0)
        {
            return result;
        }

        foreach (var rtEntityIdGrouping in dbRequests.GroupBy(x => x.CkTypeId))
        {
            var ckTypeGraph = ckCache.GetRtCkType(repositoryDataSource.TenantId, rtEntityIdGrouping.Key);
            var collection = repositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);
            var rtEntities = await collection.DocumentsAsync(session, rtEntityIdGrouping.Select(x => x.RtId))
                .ConfigureAwait(false);

            var d = rtEntities.ToDictionary(x => x.RtId, x => x);
            // AB#10489: the read is raw by id within the collection, so it also finds a record of a sibling type (or
            // one without a stored type). For a caller, such an end does not exist under the named type: it gets the
            // missing-end answer from this one code path, so the answer tells nothing about its existence.
            var acceptedTypeNames = session.GetSecurityContext().IsSystem
                ? null
                : StoredTypeMatch.AcceptedStoredTypeNames(ckTypeGraph);
            foreach (var rtEntity in rtEntityIdGrouping)
            {
                var isStored = d.TryGetValue(rtEntity.RtId, out var rtEntityValue);
                var isStoredAsAnotherType = isStored && acceptedTypeNames != null &&
                                            !StoredTypeMatch.IsStoredStrictlyAsAcceptedType(rtEntityValue!,
                                                acceptedTypeNames);
                if (isStoredAsAnotherType)
                {
                    // AB#10499: counted like every other refusal of the stored-type step (bounded labels only).
                    StoredTypeWriteRefusals.Count(StoredTypeWriteRefusals.Paths.GraphValidation,
                        rtEntityValue!.CkTypeId == null
                            ? StoredTypeWriteRefusals.Reasons.UntypedRecord
                            : StoredTypeWriteRefusals.Reasons.AnotherType);
                }

                if (!isStored || isStoredAsAnotherType)
                {
                    operationResult.AddMessage(MessageCodes.EntityNotFound(
                        originFileResolver.Resolve(repositoryDataSource.TenantId),
                        repositoryDataSource.TenantId,
                        rtEntity.CkTypeId, rtEntity.RtId));
                }
                else
                {
                    result.Add(rtEntity, rtEntityValue!);
                }
            }
        }

        return result;
    }
}