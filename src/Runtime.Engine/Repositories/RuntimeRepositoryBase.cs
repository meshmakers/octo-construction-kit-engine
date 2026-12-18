using System.Collections.Concurrent;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.RuleEngine;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Secrets;
using Meshmakers.Octo.Runtime.Engine.Security;
using Meshmakers.Octo.Runtime.Engine.StreamData;
using Microsoft.Extensions.Logging;

// ReSharper disable MemberCanBePrivate.Global

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     Represents a basic implementation of <see cref="IRuntimeRepository" />
/// </summary>
public abstract class RuntimeRepositoryBase : IRuntimeRepository
{
    /// <summary>
    ///     Timestamp of the last CK cache reload triggered by a type lookup miss, per tenant
    ///     (AB#5415). Process-wide on purpose: a repository instance is created per call, so
    ///     instance state could never rate-limit anything.
    /// </summary>
    private static readonly ConcurrentDictionary<string, DateTime> LastStaleCkCacheReloadUtc = new();

    /// <summary>
    ///     Minimum distance between two stale-cache reloads of the same tenant. Settable for tests.
    /// </summary>
    internal static TimeSpan StaleCkCacheReloadCooldown { get; set; } = TimeSpan.FromMinutes(1);

    private readonly ICkCacheService _ckCacheService;
    private readonly IDataPermissionResolver? _dataPermissionResolver;
    private readonly IAuditEventSink? _auditEventSink;
    private readonly ILogger? _logger;

    /// <summary>
    ///     Creates a new instance of <see cref="RuntimeRepositoryBase" />
    /// </summary>
    /// <param name="tenantId">The id of the tenant to request services</param>
    /// <param name="ckCacheService">Construction kit cache service</param>
    /// <param name="repositoryDataSource">The corresponding repository data source</param>
    /// <param name="bulkRtMutation"></param>
    /// <param name="dataPermissionResolver">
    ///     Optional data-permission resolver (AB#4973); when absent, write-side data permissions are
    ///     not enforced (backward-compatible)
    /// </param>
    /// <param name="auditEventSink">Optional audit sink for AuditOnly permission violations</param>
    /// <param name="logger">
    ///     Optional logger; used to report a stale CK cache that had to be reloaded (AB#5415)
    /// </param>
    protected RuntimeRepositoryBase(string tenantId, ICkCacheService ckCacheService,
        IRepositoryDataSource repositoryDataSource,
        IBulkRtMutation bulkRtMutation,
        IDataPermissionResolver? dataPermissionResolver = null,
        IAuditEventSink? auditEventSink = null,
        ILogger? logger = null)
    {
        BulkRtMutation = bulkRtMutation;
        RepositoryDataSource = repositoryDataSource;
        TenantId = tenantId;
        _ckCacheService = ckCacheService;
        _dataPermissionResolver = dataPermissionResolver;
        _auditEventSink = auditEventSink;
        _logger = logger;
    }

    /// <summary>
    ///     The bulk mutation implementation
    /// </summary>
    protected IBulkRtMutation BulkRtMutation { get; }

    /// <summary>
    ///     Optional audit sink for data-permission audit events (AB#4973).
    /// </summary>
    protected IAuditEventSink? AuditEventSink => _auditEventSink;

    /// <summary>
    ///     Returns the data source of the repository
    /// </summary>
    protected IRepositoryDataSource RepositoryDataSource { get; }

    /// <inheritdoc />
    public string TenantId { get; }

    /// <summary>
    /// Loads the cache for the tenant using the provided cache service.
    /// </summary>
    /// <param name="cacheService">The cache service to use for loading the cache.</param>
    public async Task LoadCacheForTenantAsync(ICkCacheService cacheService)
    {
        await RefreshCkCacheServiceAsync(cacheService).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public abstract Task<IOctoSession> GetSessionAsync();

    /// <inheritdoc />
    public virtual async Task<RtEntity?> GetRtEntityByRtIdAsync(IOctoSession session, RtEntityId rtEntityId)
    {
        var ckTypeGraph = await GetCkTypeGraphAsync(rtEntityId.CkTypeId).ConfigureAwait(false);
        var rtCollection = RepositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);

        return await rtCollection.DocumentAsync(session, rtEntityId.RtId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<TEntity?> GetRtEntityByRtIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId).ConfigureAwait(false);
        var rtCollection = RepositoryDataSource.GetRtCollection<TEntity>(ckTypeGraph);

        return await rtCollection.DocumentAsync(session, rtId).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<IReadOnlyList<RtEntity>> GetRawRtEntitiesByRtIdAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyCollection<OctoObjectId> rtIds)
    {
        if (rtIds.Count == 0)
        {
            return [];
        }

        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId).ConfigureAwait(false);
        var rtCollection = RepositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);

        return await rtCollection.DocumentsAsync(session, rtIds).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IResultSet<RtEntity>> GetRtEntitiesByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        IReadOnlyList<OctoObjectId> rtIds, RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null)
    {
        return await GetRtEntitiesByIdAsync<RtEntity>(session, ckTypeId, rtIds, rtEntityQueryOptions, skip, take)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IResultSet<TEntity>> GetRtEntitiesByIdAsync<TEntity>(IOctoSession session,
        IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        return await GetRtEntitiesByIdAsync<TEntity>(session, ckTypeId, rtIds, rtEntityQueryOptions, skip, take)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IResultSet<RtEntity>> GetRtEntitiesByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions rtEntityQueryOptions, int? skip = null,
        int? take = null)
    {
        return await GetRtEntitiesByTypeAsync<RtEntity>(session, ckTypeId, rtEntityQueryOptions, skip, take)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IResultSet<TEntity>> GetRtEntitiesByTypeAsync<TEntity>(IOctoSession session,
        RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        return await GetRtEntitiesByTypeAsync<TEntity>(session, ckTypeId, rtEntityQueryOptions, skip, take)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task<IResultSet<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        RtEntityId rtEntityId,
        RtAssociationExtendedQueryOptions associationExtendedQueryOptions)
    {
        var r = await RepositoryDataSource.GetRtAssociationsAsync(session, [rtEntityId], associationExtendedQueryOptions)
            .ConfigureAwait(false);

        return r.Values.FirstOrDefault() ??
               new ResultSet<RtAssociation>(new List<RtAssociation>(), 0, null, null);
    }

    /// <inheritdoc />
    public async Task<IMultipleOriginResultSet<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        IEnumerable<RtEntityId> rtEntityIds, RtAssociationExtendedQueryOptions associationExtendedQueryOptions)
    {
        return await RepositoryDataSource.GetRtAssociationsAsync(session, rtEntityIds, associationExtendedQueryOptions)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RtAssociation?> GetRtAssociationOrDefaultAsync(IOctoSession session, RtEntityId originRtEntityId,
        RtEntityId targetRtEntityId, RtCkId<CkAssociationRoleId> ckRoleId)
    {
        return await RepositoryDataSource
            .GetRtAssociationOrDefaultAsync(session, originRtEntityId, targetRtEntityId, ckRoleId)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IQueryable<TEntity>> AsQueryableAsync<TEntity>(IOctoSession? session = null)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        var ckTypeGraph = await GetCkTypeGraphAsync(ckTypeId).ConfigureAwait(false);
        var rtCollection = RepositoryDataSource.GetRtCollection<TEntity>(ckTypeGraph);

        return await rtCollection.AsQueryableAsync(session).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public IQueryable<TEntity> AsQueryable<TEntity>(IOctoSession? session = null) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        var t = GetCkTypeGraphAsync(ckTypeId);
        t.Wait();
        var ckTypeGraph = t.Result;
        var rtCollection = RepositoryDataSource.GetRtCollection<TEntity>(ckTypeGraph);

        return rtCollection.AsQueryable(session);
    }

    /// <inheritdoc />
    public abstract Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByTypeAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions rtEntityQueryOptions,
        ICollection<NavigationPair> roleIdDirectionPairs, int? skip = null, int? take = null);

    /// <inheritdoc />
    public abstract Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByIdAsync(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions rtEntityQueryOptions, IEnumerable<NavigationPair> roleIdDirectionPairs, int? skip = null,
        int? take = null);

    /// <inheritdoc />
    public RtAssociation CreateTransientRtAssociation(RtEntityId originRtEntityId, RtCkId<CkAssociationRoleId> ckRoleId,
        RtEntityId targetRtEntityId)
    {
        return RepositoryDataSource.CreateTransientRtAssociation(originRtEntityId, ckRoleId, targetRtEntityId);
    }

    /// <inheritdoc />
    public async Task<RtEntity> CreateTransientRtEntityByRtCkIdAsync(RtCkId<CkTypeId> rtCkTypeId)
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var ckTypeGraph = cacheService.GetRtCkType(TenantId, rtCkTypeId);
        return CreateTransientRtEntity<RtEntity>(ckTypeGraph);
    }

    /// <inheritdoc />
    public async Task<RtEntity> CreateTransientRtEntityAsync(CkId<CkTypeId> ckTypeId)
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var ckTypeGraph = cacheService.GetCkType(TenantId, ckTypeId);
        return CreateTransientRtEntity<RtEntity>(ckTypeGraph);
    }

    /// <inheritdoc />
    public async Task<TEntity> CreateTransientRtEntityAsync<TEntity>() where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        if (string.IsNullOrWhiteSpace(ckTypeId.FullName))
        {
            throw RuntimeRepositoryException.CkTypeIdMissingForType(typeof(TEntity));
        }

        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var ckTypeGraph = cacheService.GetRtCkType(TenantId, ckTypeId);
        if (ckTypeGraph == null)
        {
            throw RuntimeRepositoryException.RtCkTypeIdDoesNotExistInCache(ckTypeId);
        }

        return CreateTransientRtEntity<TEntity>(ckTypeGraph);
    }

    /// <inheritdoc />
    public virtual async Task InsertOneRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, RtEntity rtEntity)
    {
        await InsertOneRtEntityAsync<RtEntity>(session, rtEntity.GetRtCkTypeId(), rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public virtual async Task InsertOneRtEntityAsync<TEntity>(IOctoSession session, TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        await InsertOneRtEntityAsync(session, rtEntity.GetRtCkTypeId(), rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task InsertManyRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        ICollection<RtEntity> rtEntities)
    {
        await InsertManyRtEntityAsync<RtEntity>(session, ckTypeId, rtEntities).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task InsertManyRtEntityAsync<TEntity>(IOctoSession session, ICollection<TEntity> rtEntities)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        await InsertManyRtEntityAsync(session, ckTypeId, rtEntities).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity)
    {
        await ReplaceOneRtEntityByIdAsync<RtEntity>(session, rtEntity.GetRtCkTypeId(), rtId, rtEntity)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        await ReplaceOneRtEntityByIdAsync(session, rtEntity.GetRtCkTypeId(), rtId, rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity, ulong expectedRtVersion)
    {
        await ApplyVersionedChangeAsync(session, EntityUpdateInfo<RtEntity>.CreateReplace(
            new RtEntityId(ckTypeId, rtId), rtEntity, expectedRtVersion)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity,
        ulong expectedRtVersion)
        where TEntity : RtEntity, new()
    {
        await ApplyVersionedChangeAsync(session, EntityUpdateInfo<TEntity>.CreateReplace(
            new RtEntityId(rtEntity.GetRtCkTypeId(), rtId), rtEntity, expectedRtVersion)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity, ulong expectedRtVersion)
    {
        await ApplyVersionedChangeAsync(session, EntityUpdateInfo<RtEntity>.CreateUpdate(
            new RtEntityId(ckTypeId, rtId), rtEntity, expectedRtVersion)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity,
        ulong expectedRtVersion)
        where TEntity : RtEntity, new()
    {
        await ApplyVersionedChangeAsync(session, EntityUpdateInfo<TEntity>.CreateUpdate(
            new RtEntityId(RtEntityExtensions.GetRtCkTypeId<TEntity>(), rtId), rtEntity, expectedRtVersion))
            .ConfigureAwait(false);
    }

    private async Task ApplyVersionedChangeAsync<TEntity>(IOctoSession session, EntityUpdateInfo<TEntity> info)
        where TEntity : RtEntity
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await ApplyChangesGuardedAsync(session, cacheService, [info], [], BulkRtMutationOptions.Default)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        RtEntity rtEntity)
    {
        var ckTypeId = rtEntity.CkTypeId ?? throw PersistenceException.CkTypeIdNotSet();
        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationReplace,
            () => ReplaceOneRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReplaceOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationReplace,
            () => ReplaceOneRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity)
    {
        await UpdateOneRtEntityByIdAsync<RtEntity>(session, ckTypeId, rtId, rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        await UpdateOneRtEntityByIdAsync(session, ckTypeId, rtId, rtEntity).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        RtEntity rtEntity)
    {
        var ckTypeId = rtEntity.CkTypeId ?? throw PersistenceException.CkTypeIdNotSet();
        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationUpdate,
            () => UpdateOneRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationUpdate,
            () => UpdateOneRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateManyRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        RtEntity rtEntity)
    {
        var ckTypeId = rtEntity.CkTypeId ?? throw PersistenceException.CkTypeIdNotSet();
        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationUpdate,
            () => UpdateManyRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpdateManyRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        await GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationUpdate,
            () => UpdateManyRtEntityAsync(session, ckTypeId, fieldFilterCriteria, rtEntity)).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteOneRtEntityByRtIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        DeleteOptions deleteOptions)
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var resolvedCkTypeId =
            await ResolveConcreteCkTypeIdForDeleteAsync(session, cacheService, ckTypeId, rtId).ConfigureAwait(false);
        if (resolvedCkTypeId == null)
        {
            throw CreateEntityNotFoundException(ckTypeId, rtId, RtDataAction.Delete, deleteOptions.Strategy);
        }

        var entitiesUpdate = new[] { EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(resolvedCkTypeId, rtId)) };
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.FromDeleteOptions(deleteOptions), addressedCkTypeIdOfDelete: ckTypeId)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteOneRtEntityByRtIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId,
        DeleteOptions deleteOptions) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var resolvedCkTypeId =
            await ResolveConcreteCkTypeIdForDeleteAsync(session, cacheService, ckTypeId, rtId).ConfigureAwait(false);
        if (resolvedCkTypeId == null)
        {
            throw CreateEntityNotFoundException(ckTypeId, rtId, RtDataAction.Delete, deleteOptions.Strategy);
        }

        var entitiesUpdate = new[] { EntityUpdateInfo<TEntity>.CreateDelete(new RtEntityId(resolvedCkTypeId, rtId)) };
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.FromDeleteOptions(deleteOptions), addressedCkTypeIdOfDelete: ckTypeId)
            .ConfigureAwait(false);
    }

    // For delete-by-id with an abstract CK type, find the concrete CkTypeId of the entity at this
    // RtId. The validator rejects abstract types on insert/update/replace (correct: a concrete
    // subtype is required), but for delete the RtId is enough to identify the concrete entity.
    // Returns null when the entity does not exist or is stored as a type outside the addressed subtree;
    // the caller answers not found, as for a concrete type and as for a record the caller may not see.
    // The type write restriction is judged on the addressed type and its subtree before any read, so a
    // refused caller gets the same answer for an existing and a missing rtId.
    //
    // The probe order is backend-aware:
    //   1. Try the abstract base's collection first. In storage backends that share a single
    //      collection per inheritance tree (MongoDB: e.g. RtEntity_SystemIdentityIdentityProvider),
    //      this is one cheap query that resolves the concrete type via the document's CkTypeId
    //      discriminator. In per-concrete-type backends (LocalDirectory) it is a no-op miss.
    //   2. Fall back to iterating concrete derived types, probing each collection by RtId. First
    //      hit wins; misses are cheap.
    private async Task<RtCkId<CkTypeId>?> ResolveConcreteCkTypeIdForDeleteAsync(IOctoSession session,
        ICkCacheService cacheService, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId)
    {
        var ckTypeGraph = cacheService.GetRtCkType(TenantId, ckTypeId);
        if (ckTypeGraph == null || !ckTypeGraph.IsAbstract)
        {
            return ckTypeId;
        }

        await ThrowIfTypeWriteRestrictedAsync(session,
                [new TypeWriteTarget(ckTypeId, rtId, TypeWriteAccessGuard.OperationDelete, ExactType: false)],
                DefaultWriteGuard.PathWriteFunnel)
            .ConfigureAwait(false);

        var acceptedStoredTypeNames = StoredTypeMatch.AcceptedStoredTypeNames(ckTypeGraph);
        var abstractCollection = RepositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph);
        var existing = await abstractCollection.DocumentAsync(session, rtId).ConfigureAwait(false);
        if (existing?.CkTypeId != null)
        {
            var isInAddressedSubtree =
                acceptedStoredTypeNames.Contains(existing.CkTypeId.SemanticVersionedFullName);
            return isInAddressedSubtree ? existing.CkTypeId : null;
        }

        foreach (var derivedTypeId in ckTypeGraph.GetAllDerivedTypes(false))
        {
            var derivedRtCkId = derivedTypeId.ToRtCkId();
            var derivedGraph = cacheService.GetRtCkType(TenantId, derivedRtCkId);
            if (derivedGraph == null || derivedGraph.IsAbstract)
            {
                continue;
            }

            var derivedCollection = RepositoryDataSource.GetRtCollection<RtEntity>(derivedGraph);
            var match = await derivedCollection.DocumentAsync(session, rtId).ConfigureAwait(false);
            if (match != null)
            {
                var storedCkTypeId = match.CkTypeId ?? derivedRtCkId;
                var isInAddressedSubtree =
                    acceptedStoredTypeNames.Contains(storedCkTypeId.SemanticVersionedFullName);
                return isInAddressedSubtree ? storedCkTypeId : null;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task DeleteOneRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions)
    {
        return GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationDelete,
            () => DeleteOneRtEntityAsync<RtEntity>(session, ckTypeId, fieldFilterCriteria, deleteOptions));
    }

    /// <inheritdoc />
    public Task DeleteOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        return GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationDelete,
            () => DeleteOneRtEntityAsync<TEntity>(session, ckTypeId, fieldFilterCriteria, deleteOptions));
    }

    /// <inheritdoc />
    public Task DeleteManyRtEntitiesAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions)
    {
        return GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationDelete,
            () => DeleteManyRtEntitiesAsync<RtEntity>(session, ckTypeId, fieldFilterCriteria, deleteOptions));
    }

    /// <inheritdoc />
    public Task DeleteManyRtEntitiesAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions) where TEntity : RtEntity, new()
    {
        var ckTypeId = RtEntityExtensions.GetRtCkTypeId<TEntity>();

        return GuardFilterWriteAsync(session, ckTypeId, TypeWriteAccessGuard.OperationDelete,
            () => DeleteManyRtEntitiesAsync<TEntity>(session, ckTypeId, fieldFilterCriteria, deleteOptions));
    }

    /// <summary>
    ///     The single write funnel with data-permission enforcement (AB#4973) and the type write restriction
    ///     (<c>writeAccess</c>, AB#8574): system sessions pass through untouched; the data-permission guard is dormant
    ///     on tenants without policies; the stored-type step (AB#10489) holds for every non-system caller; denied
    ///     changes reject the whole set atomically with a <see cref="RuntimeRepositoryException" />.
    ///     <paramref name="addressedCkTypeIdOfDelete" /> is the type a delete by id was addressed with; a record the
    ///     caller may not see is then refused under that type, as a missing record of it is. Internal (not private)
    ///     only so the tests can pass options the public API does not offer (bulk mode, AB#10499).
    /// </summary>
    internal async Task ApplyChangesGuardedAsync(IOctoSession session, ICkCacheService cacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        BulkRtMutationOptions options, OperationResult? operationResult = null, bool checkArchiveDefinitions = false,
        RtCkId<CkTypeId>? addressedCkTypeIdOfDelete = null)
    {
        var securityContext = session.GetSecurityContext();
        if (!securityContext.IsSystem)
        {
            // AB#8574: the model-declared type write restriction holds on every tenant, with or without data policies.
            // It judges the type only (never a stored entity), so it reveals nothing about existence (AB#7126).
            var writeAccessResult = new OperationResult();
            TypeWriteAccessGuard.Check(cacheService, TenantId, securityContext, entityUpdateInfoList,
                associationUpdateInfoList, writeAccessResult);
            RuntimeRepositoryException.ThrowIfOperationResultError(writeAccessResult);

            // The default writer rule: a type no enforced data policy and no writeAccess governs is written only by a
            // role of its writer set. Like the writeAccess check it judges the type only, so it reveals nothing about
            // existence.
            await CheckDefaultWritersAsync(securityContext, cacheService,
                TypeWriteAccessGuard.TargetsOf(entityUpdateInfoList, associationUpdateInfoList),
                DefaultWriteGuard.PathWriteFunnel).ConfigureAwait(false);
        }

        var mutationOptions = options;
        var rawStoredEntities = new Dictionary<RtEntityId, RtEntity?>();
        if (!securityContext.IsSystem && _dataPermissionResolver != null)
        {
            var policyTable = await _dataPermissionResolver.GetPolicyTableAsync(this).ConfigureAwait(false);
            if (policyTable.HasRules)
            {
                var guardResult = new OperationResult();
                var notVisible = new List<DataPermissionWriteGuard.NotVisibleChange>();
                await DataPermissionWriteGuard.CheckAsync(this, cacheService, _auditEventSink, session,
                        securityContext, policyTable, entityUpdateInfoList, associationUpdateInfoList,
                        guardResult, notVisible, rawStoredEntities)
                    .ConfigureAwait(false);
                if (notVisible.Count > 0)
                {
                    // AB#7126: a change of an entity the caller may not see is answered like a missing entity.
                    var firstNotVisible = notVisible[0];
                    var refusedCkTypeId = addressedCkTypeIdOfDelete ?? firstNotVisible.CkTypeId;
                    throw CreateEntityNotFoundException(refusedCkTypeId, firstNotVisible.RtId,
                        firstNotVisible.Action, options.DeleteStrategy);
                }

                RuntimeRepositoryException.ThrowIfOperationResultError(guardResult);
            }
        }

        if (!securityContext.IsSystem)
        {
            // AB#10489: every non-system write, with or without data-policy rules, changes an entity only when it is
            // stored as the named type or a type derived from it (StoredTypeTargets). The check runs inside the
            // mutation, after validation, so a record of another type is answered exactly like a missing one
            // (AB#7126), and after the type-only checks above, so a refused caller learns nothing about existence.
            mutationOptions = options with
            {
                BeforeApplyAsync = () => ThrowIfATargetIsStoredAsAnotherTypeAsync(session, cacheService,
                    entityUpdateInfoList, associationUpdateInfoList, rawStoredEntities, options.DeleteStrategy,
                    addressedCkTypeIdOfDelete, options.UseBulkMode)
            };
        }

        // After the data-permission guard: an archive the caller may not see stays a missing entity (AB#7126), the
        // refusal of the definition guard would tell its existence, status and name.
        if (checkArchiveDefinitions)
        {
            await EnsureArchiveDefinitionsUnchangedAsync(session, cacheService, entityUpdateInfoList)
                .ConfigureAwait(false);
        }

        await AuditReleasedDocumentRefusalsAsync(session, () => BulkRtMutation.ApplyChangesAsync(session,
                RepositoryDataSource, cacheService, entityUpdateInfoList, associationUpdateInfoList, mutationOptions,
                operationResult ?? new OperationResult()))
            .ConfigureAwait(false);
    }

    private async Task ThrowIfATargetIsStoredAsAnotherTypeAsync(IOctoSession session, ICkCacheService cacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        IReadOnlyDictionary<RtEntityId, RtEntity?> rawReadsOfTheGuard, DeleteStrategies deleteStrategy,
        RtCkId<CkTypeId>? addressedCkTypeIdOfDelete, bool insertsCanOverwrite)
    {
        // A bulk-mode insert can overwrite a stored record (an archived one with InsertOnly, any with Upsert), so it is
        // judged like a replace (AB#10499); a plain insert of a stored rtId fails with the persistence's duplicate key.
        var refusal = await StoredTypeTargets.FindFirstStoredAsAnotherTypeAsync(session,
                RepositoryDataSource, cacheService, entityUpdateInfoList, associationUpdateInfoList, rawReadsOfTheGuard,
                insertsCanOverwrite)
            .ConfigureAwait(false);
        if (refusal == null)
        {
            return;
        }

        // An association end the change set does not carry itself never gets here: for a caller, the graph validation
        // (GraphRuleEngine.GetEntitiesAsync) already answers an end stored outside the named type's subtree like a
        // missing end (message 9). What remains are entity changes and ends the same change set carries; a missing one
        // of those is answered by the write path with this not-found exception.
        StoredTypeWriteRefusals.Count(StoredTypeWriteRefusals.Paths.WriteFunnel, refusal.Reason);
        throw CreateEntityNotFoundException(addressedCkTypeIdOfDelete ?? refusal.Target.CkTypeId,
            refusal.Target.RtId, refusal.Target.Action, deleteStrategy);
    }

    /// <summary>
    ///     The exception a write path raises for an update, replace or delete of an entity that does not exist
    ///     (AB#7126). The write guard throws exactly this for an entity the caller may not see, so the two cases
    ///     are indistinguishable. A persistence implementation overrides it with the exception its own write
    ///     path raises for a missing entity (same type and message shape).
    /// </summary>
    /// <param name="ckTypeId">The type of the entity</param>
    /// <param name="rtId">The runtime id of the entity</param>
    /// <param name="action">Write for an update or replace, Delete for a delete</param>
    /// <param name="deleteStrategy">The delete strategy of the change set (an archive is an update)</param>
    protected virtual Exception CreateEntityNotFoundException(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtDataAction action, DeleteStrategies deleteStrategy)
    {
        return RuntimeRepositoryException.EntityNotFound(ckTypeId, rtId);
    }

    /// <inheritdoc />
    public async Task ApplyChangesAsync(IOctoSession session,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        DeleteOptions deleteOptions,
        OperationResult operationResult)
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await ApplyChangesGuardedAsync(session, cacheService, entityUpdateInfoList,
                associationUpdateInfoList, BulkRtMutationOptions.FromDeleteOptions(deleteOptions), operationResult,
                checkArchiveDefinitions: true)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     AB#7872: the generic entity API must not change what an activated archive cannot apply. Only this public
    ///     change set is checked, the stream data stores write through <c>UpdateOneRtEntityById</c>.
    /// </summary>
    private async Task EnsureArchiveDefinitionsUnchangedAsync(IOctoSession session, ICkCacheService cacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList)
    {
        foreach (var update in entityUpdateInfoList)
        {
            if (update.ModOption is not (EntityModOptions.Update or EntityModOptions.Replace)
                || update.RtId is not { } rtId || update.RtEntity == null
                || !ArchiveDefinitionGuard.IsArchive(cacheService, TenantId, update.CkTypeId, out var ckType))
            {
                continue;
            }

            // AB#11227: the raw read, not GetRtEntityByRtIdAsync - that one applies the caller's read filter, and a
            // write the caller may make must still be checked against the stored definition.
            var rawReads = await GetRawRtEntitiesByRtIdAsync(session, update.CkTypeId, [rtId]).ConfigureAwait(false);
            var stored = rawReads.Count > 0 ? rawReads[0] : null;
            if (stored != null)
            {
                ArchiveDefinitionGuard.EnsureUnchanged(cacheService, TenantId, ckType!, stored, update);
            }
        }
    }

    /// <inheritdoc />
    public Task ApplyChangesAsync(IOctoSession session,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        OperationResult operationResult)
    {
        return ApplyChangesAsync(session, entityUpdateInfoList, associationUpdateInfoList, DeleteOptions.Default,
            operationResult);
    }

    /// <inheritdoc />
    public Task ApplyChangesAsync(IOctoSession session,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        OperationResult operationResult)
    {
        return ApplyChangesAsync(session, new List<IEntityUpdateInfo<RtEntity>>(), associationUpdateInfoList,
            operationResult);
    }

    /// <inheritdoc />
    public Task ApplyChangesAsync(IOctoSession session,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        OperationResult operationResult)
    {
        return ApplyChangesAsync(session, entityUpdateInfoList,
            new List<AssociationUpdateInfo>(), operationResult);
    }

    /// <inheritdoc />
    public Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        DeleteOptions deleteOptions,
        OperationResult operationResult)
    {
        return ApplyChangesAsync(session, entityUpdateInfoList,
            new List<AssociationUpdateInfo>(), deleteOptions, operationResult);
    }

    /// <inheritdoc />
    public Task<OctoObjectId> UploadTemporaryLargeBinaryAsync(IOctoSession session, string filename, string contentType,
        DateTime expiryDateTime,
        Stream stream, CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.UploadTemporaryBinaryAsync(session, filename, contentType, expiryDateTime, stream,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<OctoObjectId> ReplaceTemporaryLargeBinaryAsync(IOctoSession session, string filename,
        string contentType, Stream stream,
        CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.ReplaceTemporaryLargeBinaryAsync(session, filename, contentType, stream,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteTemporaryLargeBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        await RepositoryDataSource.DeleteTemporaryLargeBinaryAsync(session, largeBinaryId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteExpiredTemporaryLargeBinariesAsync(IOctoSession session, DateTime expiryDateTime,
        CancellationToken cancellationToken = default)
    {
        await RepositoryDataSource.DeleteExpiredTemporaryLargeBinariesAsync(session, expiryDateTime, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAllTemporaryLargeBinariesAsync(IOctoSession session,
        CancellationToken cancellationToken = default)
    {
        await RepositoryDataSource.DeleteAllTemporaryLargeBinariesAsync(session, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IDownloadStreamHandler> DownloadLargeBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.DownloadBinaryAsync(session, largeBinaryId,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetLargeBinaryInfoAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.GetBinaryInfoAsync(session, largeBinaryId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetTemporaryLargeBinaryAsync(IOctoSession session, OctoObjectId binaryId,
        CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.GetTemporaryBinaryAsync(session, binaryId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetTemporaryLargeBinaryAsync(IOctoSession session, string fileName,
        CancellationToken cancellationToken = default)
    {
        return RepositoryDataSource.GetTemporaryBinaryAsync(session, fileName, cancellationToken);
    }

    /// <summary>
    /// Gets the construction kit type graph from the cache service
    /// </summary>
    /// <param name="ckTypeId">The ck type id</param>
    /// <returns></returns>
    /// <exception cref="CkCacheException">CkTypeId does not exist in the cache</exception>
    public async Task<CkTypeGraph> GetCkTypeGraphAsync(RtCkId<CkTypeId> ckTypeId)
    {
        // Read BEFORE the load: a cache this call had to load itself is as fresh as the repository
        // can make it, so a miss on it is real and reloading again would only repeat it.
        var wasAlreadyLoaded = _ckCacheService.IsTenantLoaded(TenantId);

        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        if (cacheService.TryGetRtCkType(TenantId, ckTypeId, out var ckTypeGraph))
        {
            return ckTypeGraph;
        }

        // AB#5415: a loaded tenant cache is never re-read on its own. Every path that invalidates
        // it after a CK model import - the communication controller's CkModelChanged broadcast to
        // the adapters, the PreUpdateTenant/PosUpdateTenant pair inside the services - is a
        // best-effort push with no acknowledgement, so a broken hub connection, a controller
        // restart between the Pre and the Pos message, or an event published before this process
        // started all lose it silently. The cache then keeps answering from the model that was
        // current when it was loaded, and every execution fails with the exact error the import
        // just repaired until someone runs ClearCache by hand. A miss is the one moment the
        // staleness becomes observable, so reload once here and look again before giving up.
        if (wasAlreadyLoaded
            && await TryReloadStaleCkCacheAsync(cacheService, ckTypeId).ConfigureAwait(false)
            && cacheService.TryGetRtCkType(TenantId, ckTypeId, out ckTypeGraph))
        {
            return ckTypeGraph;
        }

        // Let the cache raise its own miss: several services catch CkCacheException to mean "this
        // tenant never imported that CK library" (the AI token-lease reader, the adapter's caller
        // binding, identity group assignment), and throwing anything else here would slip past
        // every one of them. The former RuntimeRepositoryException branch below the lookup was
        // dead code for the same reason - GetRtCkType threw before a null could be returned.
        return cacheService.GetRtCkType(TenantId, ckTypeId);
    }

    /// <summary>
    ///     Reloads this tenant's CK model cache after a type lookup missed, at most once per
    ///     <see cref="StaleCkCacheReloadCooldown" /> (AB#5415). Returns true when this call actually
    ///     reloaded, i.e. when a second lookup is worth doing.
    /// </summary>
    /// <remarks>
    ///     The cooldown is the whole point of the guard: a pipeline that references a genuinely
    ///     unknown type misses on every single execution - roughly 100 per second on the adapter that
    ///     produced AB#5415 - and a reload is a full model resolve against the repository. Without it
    ///     the self-heal would cost far more than the stale cache it repairs.
    /// </remarks>
    private async Task<bool> TryReloadStaleCkCacheAsync(ICkCacheService cacheService, RtCkId<CkTypeId> ckTypeId)
    {
        if (!TryEnterStaleCkCacheReload(TenantId, StaleCkCacheReloadCooldown))
        {
            return false;
        }

        _logger?.LogWarning(
            "Construction Kit type '{RtCkTypeId}' is missing from the loaded CK cache of tenant '{TenantId}'. " +
            "Reloading the model - the cache was not invalidated after the type was added (AB#5415)",
            ckTypeId, TenantId);

        // Unload first: the model loader short-circuits on an already loaded tenant, so a refresh
        // without it is a no-op. A concurrent execution that finds the cache unloaded meanwhile
        // reloads it through GetCkCacheServiceAsync, which the loader serialises on one load.
        if (cacheService.IsTenantLoaded(TenantId))
        {
            cacheService.Unload(TenantId);
        }

        await RefreshCkCacheServiceAsync(cacheService).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    ///     Claims the right to reload <paramref name="tenantId" />'s CK cache, or returns false when
    ///     another miss did so within <paramref name="cooldown" />. The compare-and-swap loop keeps
    ///     concurrent executions - the normal case on an adapter - down to a single reload.
    /// </summary>
    private static bool TryEnterStaleCkCacheReload(string tenantId, TimeSpan cooldown)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            if (LastStaleCkCacheReloadUtc.TryGetValue(tenantId, out var last))
            {
                if (now - last < cooldown)
                {
                    return false;
                }

                if (LastStaleCkCacheReloadUtc.TryUpdate(tenantId, now, last))
                {
                    return true;
                }
            }
            else if (LastStaleCkCacheReloadUtc.TryAdd(tenantId, now))
            {
                return true;
            }
        }
    }

    /// <summary>
    ///     Returns the cache service used to access the construction kit model
    /// </summary>
    protected async Task<ICkCacheService> GetCkCacheServiceAsync()
    {
        if (!_ckCacheService.IsTenantLoaded(TenantId))
        {
            await RefreshCkCacheServiceAsync(_ckCacheService).ConfigureAwait(false);
        }

        return _ckCacheService;
    }

    /// <summary>
    ///     Refresh the cache service
    /// </summary>
    /// <param name="ckCacheService"></param>
    /// <returns></returns>
    protected abstract Task RefreshCkCacheServiceAsync(ICkCacheService ckCacheService);

    /// <inheritdoc />
    public virtual Task<(IReadOnlyList<RtEntity> Entities, bool IsSharedCollection)> GetRtEntitiesByTypeForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId)
    {
        throw new NotSupportedException(
            "GetRtEntitiesByTypeForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can access entity collections without CK cache validation.");
    }

    /// <inheritdoc />
    public virtual Task DeleteOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, OctoObjectId rtId)
    {
        throw new NotSupportedException(
            "DeleteOneRtEntityForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can access entity collections without CK cache validation.");
    }

    /// <inheritdoc />
    public virtual Task InsertOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, RtEntity rtEntity)
    {
        throw new NotSupportedException(
            "InsertOneRtEntityForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can access entity collections without CK cache validation.");
    }

    /// <inheritdoc />
    public virtual Task UpdateCkTypeIdForMigrationAsync(
        IOctoSession session, OctoObjectId rtId, RtCkId<CkTypeId> newCkTypeId)
    {
        throw new NotSupportedException(
            "UpdateCkTypeIdForMigrationAsync is not supported by this repository implementation.");
    }

    /// <inheritdoc />
    public virtual Task<int> UpdateAssociationCkTypeIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> oldCkTypeId, RtCkId<CkTypeId> newCkTypeId)
    {
        throw new NotSupportedException(
            "UpdateAssociationCkTypeIdsForMigrationAsync is not supported by this repository implementation.");
    }

    /// <inheritdoc />
    public virtual Task<int> UpdateAssociationRoleIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkAssociationRoleId> oldRoleId, RtCkId<CkAssociationRoleId> newRoleId)
    {
        throw new NotSupportedException(
            "UpdateAssociationRoleIdsForMigrationAsync is not supported by this repository implementation.");
    }

    /// <inheritdoc />
    public virtual Task<bool> DropCollectionIfEmptyForMigrationAsync(RtCkId<CkTypeId> rtCkTypeId)
    {
        throw new NotSupportedException(
            "DropCollectionIfEmptyForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can drop collections without CK cache validation.");
    }

    /// <inheritdoc />
    public virtual Task RewriteAttributeValueForMigrationAsync(
        IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        OctoObjectId rtId,
        string attributeId,
        object? newValue)
    {
        throw new NotSupportedException(
            "RewriteAttributeValueForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can mutate a single attribute slot without CK cache validation.");
    }

    /// <inheritdoc />
    public virtual Task<bool> RewriteAttributeValueIfUnchangedForMigrationAsync(
        IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        OctoObjectId rtId,
        string attributeId,
        object? expectedValue,
        object? newValue)
    {
        throw new NotSupportedException(
            "RewriteAttributeValueIfUnchangedForMigrationAsync is not supported by this repository implementation. " +
            "This method requires a repository that can conditionally mutate a single attribute slot without CK cache validation.");
    }

    private TEntity CreateTransientRtEntity<TEntity>(CkTypeGraph ckTypeGraph)
        where TEntity : RtEntity, new()
    {
        if (ckTypeGraph.IsAbstract)
        {
            throw RuntimeRepositoryException.CkTypeIdIsAbstract(TenantId, ckTypeGraph.CkTypeId);
        }

        var rtEntity = new TEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = ckTypeGraph.CkTypeId.ToRtCkId()
        };
        foreach (var ckTypeAttributeDto in ckTypeGraph.AllAttributes.Values)
        {
            object? value = null;
            // AB#5528/AB#5532: a transient entity never carries a Secret value - Secret attributes take
            // no default (the compiler forbids them), so nothing reaches a Secret slot here and the
            // write step has nothing to do. Values assigned later are normalised when the entity is
            // written (BulkRtMutation, BulkInsertRtEntitiesAsync).
            if (ckTypeAttributeDto.DefaultValues != null && ckTypeAttributeDto.DefaultValues.Any()
                && ckTypeAttributeDto.ValueType != AttributeValueTypesDto.Secret)
            {
                switch (ckTypeAttributeDto.ValueType)
                {
                    case AttributeValueTypesDto.StringArray:
                    case AttributeValueTypesDto.IntArray:
                        value = ckTypeAttributeDto.DefaultValues;
                        break;
                    default:
                        value = ckTypeAttributeDto.DefaultValues.First();
                        break;
                }
            }

            if (value != null)
            {
                rtEntity.SetAttributeValue(ckTypeAttributeDto.AttributeName, ckTypeAttributeDto.ValueType, value);
            }
        }

        return rtEntity;
    }

    /// <summary>
    ///     Gets entities based on the query options.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtIds">Object ids of the runtime entities</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns>Returns a result set of the given type</returns>
    protected abstract Task<IResultSet<TEntity>> GetRtEntitiesByIdAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId,
        IReadOnlyList<OctoObjectId> rtIds, RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null) where TEntity : RtEntity, new();

    /// <summary>
    ///     Inserts a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntity">Object to insert</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected virtual async Task InsertOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        rtEntity.CkTypeId = ckTypeId;
        var entitiesUpdate = new[] { EntityUpdateInfo<TEntity>.CreateInsert(rtEntity) };
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.Default)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Inserts multiple runtime entities
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntities">Objects to insert</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected virtual async Task InsertManyRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        ICollection<TEntity> rtEntities)
        where TEntity : RtEntity, new()
    {
        List<EntityUpdateInfo<TEntity>> entitiesUpdate = [];
        foreach (var rtEntity in rtEntities)
        {
            rtEntity.CkTypeId = ckTypeId;
            entitiesUpdate.Add(EntityUpdateInfo<TEntity>.CreateInsert(rtEntity));
        }

        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.Default)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Deletes all entities with the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="deleteOptions">Options of the delete operation</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected abstract Task DeleteManyRtEntitiesAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, DeleteOptions deleteOptions) where TEntity : RtEntity, new();

    /// <summary>
    ///     Deletes a single runtime entity by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="deleteOptions">Options of the delete operation</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected abstract Task DeleteOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, DeleteOptions deleteOptions) where TEntity : RtEntity, new();

    /// <summary>
    ///     Updates a single runtime entity by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime entity object as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected abstract Task UpdateOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity) where TEntity : RtEntity, new();

    /// <summary>
    ///     Updates a single runtime entity. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected virtual async Task UpdateOneRtEntityByIdAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        OctoObjectId rtId,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var rtEntityId = new RtEntityId(ckTypeId, rtId);
        var entitiesUpdate = new[] { EntityUpdateInfo<TEntity>.CreateUpdate(rtEntityId, rtEntity) };
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.Default)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Updates the multiple runtime entities by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime entity object as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected abstract Task UpdateManyRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity) where TEntity : RtEntity, new();

    /// <summary>
    ///     Replace a single runtime entity by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime entity object as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected abstract Task ReplaceOneRtEntityAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria, TEntity rtEntity) where TEntity : RtEntity, new();

    /// <summary>
    ///     Replace a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    protected virtual async Task ReplaceOneRtEntityByIdAsync<TEntity>(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        OctoObjectId rtId,
        TEntity rtEntity)
        where TEntity : RtEntity, new()
    {
        var rtEntityId = new RtEntityId(ckTypeId, rtId);
        var entitiesUpdate = new[] { EntityUpdateInfo<TEntity>.CreateReplace(rtEntityId, rtEntity) };
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await ApplyChangesGuardedAsync(session, cacheService, entitiesUpdate,
                [], BulkRtMutationOptions.Default)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     Gets entities based on the query options.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    protected abstract Task<IResultSet<TEntity>> GetRtEntitiesByTypeAsync<TEntity>(IOctoSession session,
        RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions rtEntityQueryOptions, int? skip = null, int? take = null) where TEntity : RtEntity, new();


    #region Advanced functionality

    /// <inheritdoc />
    public async Task<AggregatedBulkImportResult> BulkInsertRtEntitiesAsync(IOctoSession session,
        IEnumerable<RtEntity> rtEntityList, BulkOperationOptions options)
    {
        var results = new List<IBulkImportResult>();
        var rtEntities = rtEntityList as IReadOnlyList<RtEntity> ?? rtEntityList.ToList();
        await ThrowIfTypeWriteRestrictedAsync(session, TypeWriteAccessGuard.TargetsOf(rtEntities),
            DefaultWriteGuard.PathBulkImport).ConfigureAwait(false);
        // AB#10489: an upsert replaces the record stored under the rtId, whatever its type; an entity without a type
        // cannot be judged and refuses the batch (fail closed).
        await ThrowIfABulkTargetIsStoredAsAnotherTypeAsync(session, rtEntities
            .Select(entity => new DataPermissionWriteGuard.NotVisibleChange(entity.CkTypeId!, entity.RtId,
                RtDataAction.Write)), exactType: true).ConfigureAwait(false);

        // The bulk import bypasses BulkRtMutation, so it meets the released-document lock here, for the whole import
        // batch before anything of it is written (design note D10): an entity that changes a released document refuses
        // the batch, one that carries its stored content is left out (no write).
        var lockCacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        rtEntities = await AuditReleasedDocumentRefusalsAsync(session, () => ReleasedDocumentLock.FilterImportAsync(
            session, RepositoryDataSource, lockCacheService, rtEntities)).ConfigureAwait(false);
        foreach (var groupedEntities in rtEntities.GroupBy(x => x.CkTypeId))
        {
            if (groupedEntities.Key == null)
            {
                throw PersistenceException.CkTypeIdNotSet();
            }

            var ckTypeGraph = await GetCkTypeGraphAsync(groupedEntities.Key).ConfigureAwait(false);

            // AB#5532: the bulk import bypasses BulkRtMutation, so it runs the Secret write step itself
            // (insert semantics: "" is not set, plaintext is encrypted, protected
            // values - e.g. preserved by the import's upsert preservation - pass through). Required
            // secrets are not enforced here: the import reports missing mandatory attributes itself
            // (AB#4772, ImportRtModelCommand.FindMissingMandatoryAttributes).
            var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
            var entities = groupedEntities.ToList();
            if (BulkRtMutation.SecretWriteNormalizer.HasSecretAttributes(cacheService, TenantId, ckTypeGraph))
            {
                foreach (var entity in entities)
                {
                    BulkRtMutation.SecretWriteNormalizer.Normalize(cacheService, TenantId, ckTypeGraph, entity,
                        SecretWriteOperation.Insert);
                }
            }

            // AB#5945: the bulk import bypasses the pre-document modifications as well, so the
            // engine-computed display fields are evaluated here. Without it every seeded entity
            // (blueprint install, UpdateBlueprint Safe/Merge/Full, ImportRt) is written without
            // rtDisplayName, and an upsert (full replace) wipes the value a previous save computed.
            // The AutoIncrement modifier stays deliberately excluded: imports carry their numbers.
            DisplayFieldUpdateRecompute.ComputeForFullDocuments(ckTypeGraph, entities);

            results.Add(await RepositoryDataSource.GetRtCollection<RtEntity>(ckTypeGraph)
                .BulkImportAsync(session, entities, options).ConfigureAwait(false));
        }

        return new AggregatedBulkImportResult(results);
    }

    /// <inheritdoc />
    public async Task<IBulkImportResult> BulkRtAssociationsAsync(IOctoSession session,
        IEnumerable<RtAssociation> rtAssociations, BulkOperationOptions options)
    {
        IReadOnlyList<RtAssociation> associations = rtAssociations as IReadOnlyList<RtAssociation> ?? rtAssociations.ToList();
        await ThrowIfTypeWriteRestrictedAsync(session, TypeWriteAccessGuard.TargetsOf(associations),
            DefaultWriteGuard.PathBulkImport).ConfigureAwait(false);
        await ThrowIfABulkTargetIsStoredAsAnotherTypeAsync(session, associations.SelectMany(association => new[]
        {
            new DataPermissionWriteGuard.NotVisibleChange(association.OriginCkTypeId, association.OriginRtId,
                RtDataAction.Write),
            new DataPermissionWriteGuard.NotVisibleChange(association.TargetCkTypeId, association.TargetRtId,
                RtDataAction.Write)
        })).ConfigureAwait(false);
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        associations = await AuditReleasedDocumentRefusalsAsync(session,
            () => ReleasedDocumentLock.FilterAssociationImportAsync(session, RepositoryDataSource, cacheService,
                associations)).ConfigureAwait(false);
        // D6, D7: an imported storno association meets the same storno rules as one of the write funnel.
        await ReleasedDocumentLock.CheckStornosAsync(session, RepositoryDataSource, cacheService,
            new EntityRuleEngineResult<RtEntity>(), associations, []).ConfigureAwait(false);
        return await RepositoryDataSource.RtAssociations.BulkImportAsync(session, associations, options)
            .ConfigureAwait(false);
    }

    /// <summary>
    ///     AB#10489: the bulk import paths bypass the write funnel, so a caller-scoped (non-system) session meets its
    ///     stored-type step here: an entity or association end whose rtId is stored as a type outside the named type's
    ///     subtree refuses the whole batch before anything is written, answered like a missing entity. The RT import
    ///     runs them on a system session and checks the initiating caller itself (<c>ImportRtModelCommand</c>).
    /// </summary>
    private async Task ThrowIfABulkTargetIsStoredAsAnotherTypeAsync(IOctoSession session,
        IEnumerable<DataPermissionWriteGuard.NotVisibleChange> targets, bool exactType = false)
    {
        if (session.GetSecurityContext().IsSystem)
        {
            return;
        }

        var targetList = targets.ToList();
        // The declared type is not nullable, but a deserialized record can carry none (fail closed).
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        var untyped = targetList.FirstOrDefault(target => target.CkTypeId == null);
        if (untyped != null)
        {
            throw StoredTypeTargets.ThrowUntypedTarget(untyped.RtId, StoredTypeWriteRefusals.Paths.BulkImport);
        }

        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var refusal = await StoredTypeTargets.FindFirstStoredAsAnotherTypeAsync(TenantId, cacheService,
            targetList, async (addressedTypeGraph, _, rtIds) => StoredTypeTargets.ByRtId(await RepositoryDataSource
                .GetRtCollection<RtEntity>(addressedTypeGraph).DocumentsAsync(session, rtIds).ConfigureAwait(false)),
            exactType).ConfigureAwait(false);
        if (refusal != null)
        {
            StoredTypeWriteRefusals.Count(StoredTypeWriteRefusals.Paths.BulkImport, refusal.Reason);
            throw CreateEntityNotFoundException(refusal.Target.CkTypeId, refusal.Target.RtId,
                refusal.Target.Action, DeleteStrategies.Archive);
        }
    }

    /// <summary>
    ///     AB#8574: the filter-based update, replace and delete paths write in the persistence layer without the write
    ///     funnel and do not know the concrete types of the matched entities. A caller-scoped session is therefore held to
    ///     the type write restriction of the given type, its base types and every derived type before the write.
    /// </summary>
    private Task ThrowIfFilterWriteRestrictedAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, string operation) =>
        ThrowIfTypeWriteRestrictedAsync(session, [new TypeWriteTarget(ckTypeId, null, operation, ExactType: false)],
            DefaultWriteGuard.PathFilterWrite);

    private async Task GuardFilterWriteAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, string operation,
        Func<Task> write)
    {
        await ThrowIfFilterWriteRestrictedAsync(session, ckTypeId, operation).ConfigureAwait(false);
        await AuditReleasedDocumentRefusalsAsync(session, write).ConfigureAwait(false);
    }

    /// <summary>
    ///     AB#8574: the bulk import paths bypass the write funnel; a caller-scoped (non-system) session is held to the
    ///     type write restriction here as well. The RT import runs them on a system session and checks the initiating
    ///     caller itself (<c>ImportRtModelCommand</c>).
    /// </summary>
    private async Task ThrowIfTypeWriteRestrictedAsync(IOctoSession session, IEnumerable<TypeWriteTarget> targets,
        string path)
    {
        var securityContext = session.GetSecurityContext();
        if (securityContext.IsSystem)
        {
            return;
        }

        var targetList = targets as IReadOnlyList<TypeWriteTarget> ?? targets.ToList();
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        var result = new OperationResult();
        foreach (var refusal in TypeWriteAccessGuard.Find(cacheService, TenantId, securityContext.PrincipalKind,
                     securityContext.WriteChannel, targetList))
        {
            result.AddMessage(refusal);
        }

        RuntimeRepositoryException.ThrowIfOperationResultError(result);
        await CheckDefaultWritersAsync(securityContext, cacheService, targetList, path).ConfigureAwait(false);
    }

    /// <summary>
    ///     The default writer rule (<see cref="RtDefaultWritePolicy" />) for a non-system caller: Enforce refuses a write
    ///     of a type no enforced data policy and no <c>writeAccess</c> governs when the caller holds no role of the type's
    ///     writer set (message 178, nothing is written); AuditOnly publishes the would-be refusal and lets it pass. The
    ///     rule comes from the data-permission resolver; without one (or one that does not configure it) it runs in
    ///     AuditOnly, never Off.
    /// </summary>
    private async Task CheckDefaultWritersAsync(RtSecurityContext securityContext, ICkCacheService cacheService,
        IEnumerable<TypeWriteTarget> targets, string path)
    {
        var policy = _dataPermissionResolver?.DefaultWritePolicy ?? RtDefaultWritePolicy.Default;
        if (securityContext.IsSystem || DefaultWriteGuard.IsOff(policy))
        {
            return;
        }

        var policyTable = _dataPermissionResolver != null
            ? await _dataPermissionResolver.GetPolicyTableAsync(this).ConfigureAwait(false)
            : RtDataPolicyTable.Empty;
        var violations = DefaultWriteGuard.Find(cacheService, TenantId, securityContext, policyTable, policy, targets);
        var result = new OperationResult();
        await DefaultWriteGuard.ReportAsync(violations, TenantId, securityContext, path, _auditEventSink, _logger,
            result).ConfigureAwait(false);
        RuntimeRepositoryException.ThrowIfOperationResultError(result);
    }

    /// <inheritdoc />
    public async Task DeleteRtAssociationsByIdAsync(IOctoSession session, IEnumerable<OctoObjectId> associationIds)
    {
        var ids = associationIds as IReadOnlyCollection<OctoObjectId> ?? associationIds.ToList();
        var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
        await AuditReleasedDocumentRefusalsAsync(session, () => ReleasedDocumentLock.CheckAssociationDeleteAsync(
            session, RepositoryDataSource, cacheService, ids)).ConfigureAwait(false);
        await RepositoryDataSource.RtAssociations.DeleteOneAsync(session, ids).ConfigureAwait(false);
    }

    /// <summary>
    ///     Runs a write and, when the released-document lock refuses it, records one <c>Denied</c> audit entry per refused
    ///     document (<c>System/DocumentAuditEntry</c>, design note D10) before the refusal is passed on. The entries are
    ///     written in a session of their own, outside the transaction of the refused write, so they stay when the caller
    ///     aborts it.
    /// </summary>
    private async Task AuditReleasedDocumentRefusalsAsync(IOctoSession session, Func<Task> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
        catch (ReleasedDocumentLockedException refused)
        {
            await WriteDeniedAuditEntriesAsync(session, refused).ConfigureAwait(false);
            throw;
        }
    }

    private async Task<TResult> AuditReleasedDocumentRefusalsAsync<TResult>(IOctoSession session,
        Func<Task<TResult>> write)
    {
        try
        {
            return await write().ConfigureAwait(false);
        }
        catch (ReleasedDocumentLockedException refused)
        {
            await WriteDeniedAuditEntriesAsync(session, refused).ConfigureAwait(false);
            throw;
        }
    }

    private async Task WriteDeniedAuditEntriesAsync(IOctoSession session, ReleasedDocumentLockedException refused)
    {
        try
        {
            var cacheService = await GetCkCacheServiceAsync().ConfigureAwait(false);
            var entries = ReleasedDocumentDeniedAudit.CreateEntries(cacheService, TenantId,
                session.GetSecurityContext(), refused.Refusals, DateTime.UtcNow, out var auditGraph);
            if (auditGraph == null)
            {
                _logger?.LogWarning(
                    "Tenant '{TenantId}' has no System/DocumentAuditEntry type; {Count} refused write(s) of released " +
                    "documents are not audited", TenantId, refused.Refusals.Count);
                return;
            }

            using var auditSession = await GetSessionAsync().ConfigureAwait(false);
            await DocumentAuditTrail.InsertAsync(auditSession, RepositoryDataSource, auditGraph, entries)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The refusal stands either way; a failed audit write must not replace the refusal the caller gets.
            _logger?.LogError(e, "Writing the Denied audit entries of {Count} refused write(s) of released documents " +
                                 "in tenant '{TenantId}' failed", refused.Refusals.Count, TenantId);
        }
    }

    #endregion Advanced functionality
}