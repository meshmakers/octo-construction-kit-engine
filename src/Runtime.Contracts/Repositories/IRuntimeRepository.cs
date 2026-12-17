using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Contracts.Repositories;

/// <summary>
///     Interface of runtime repository, a repository that is used to access runtime entities.
/// </summary>
public interface IRuntimeRepository
{
    /// <summary>
    ///     Returns the tenant id
    /// </summary>
    string TenantId { get; }

    /// <summary>
    /// Loads the construction kit cache for the tenant based on the data in the repository.
    /// </summary>
    /// <param name="cacheService">Cache service to load the cache into</param>
    /// <returns></returns>
    Task LoadCacheForTenantAsync(ICkCacheService cacheService);

    #region Transaction Handling

    /// <summary>
    ///     Gets a new session
    /// </summary>
    /// <returns>The session object to handle a transaction</returns>
    Task<IOctoSession> GetSessionAsync();

    #endregion Transaction Handling

    #region Data query (simple)

    /// <summary>
    ///     Gets an entity by its runtime id, whatever its state (also an archived one).
    /// </summary>
    /// <remarks>
    ///     AB#11227: applies the caller's data-permission read filter like every query (enforced data policies and the
    ///     default reader rule in Enforce): an entity the caller may not read is returned as <c>null</c>, exactly as a
    ///     missing one. System sessions read unfiltered. Write checks that must see the stored document whatever the
    ///     caller may read use <see cref="GetRawRtEntitiesByRtIdAsync" />.
    /// </remarks>
    /// <param name="session">The session object</param>
    /// <param name="rtEntityId">The runtime id</param>
    /// <returns></returns>
    Task<RtEntity?> GetRtEntityByRtIdAsync(IOctoSession session, RtEntityId rtEntityId);

    /// <summary>
    ///     Gets an entity by its runtime id, whatever its state (also an archived one).
    /// </summary>
    /// <remarks>
    ///     AB#11227: applies the caller's data-permission read filter like every query (enforced data policies and the
    ///     default reader rule in Enforce): an entity the caller may not read is returned as <c>null</c>, exactly as a
    ///     missing one. System sessions read unfiltered. Write checks that must see the stored document whatever the
    ///     caller may read use <see cref="GetRawRtEntitiesByRtIdAsync" />.
    /// </remarks>
    /// <param name="session">The session object</param>
    /// <param name="rtId">The object id</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task<TEntity?> GetRtEntityByRtIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Reads the stored documents of the given runtime ids raw, in one read: by id within the collection of the
    ///     given CK type (MongoDB: the collection of its collection root; the local directory repository: the file of the
    ///     type), whatever type a document is stored as and whatever its state (also an archived one), exactly as a bulk
    ///     write replaces by id. No type, state or data-permission filter applies; ids without a document are
    ///     left out. Meant for write checks that must see what a write would overwrite.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id whose collection is read</param>
    /// <param name="rtIds">Object ids of the runtime entities</param>
    /// <returns>The stored documents found, in no particular order</returns>
    Task<IReadOnlyList<RtEntity>> GetRawRtEntitiesByRtIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        IReadOnlyCollection<OctoObjectId> rtIds);

    /// <summary>
    ///     Gets entities based on the query options.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtIds">Object ids of the runtime entities</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <returns>Returns a result set of the given type</returns>
    Task<IResultSet<RtEntity>> GetRtEntitiesByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions rtEntityQueryOptions, int? skip = null, int? take = null);

    /// <summary>
    ///     Gets entities based on the query options.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtIds">Object ids of the runtime entities</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns>Returns a result set of the given type</returns>
    Task<IResultSet<TEntity>> GetRtEntitiesByIdAsync<TEntity>(IOctoSession session, IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions rtEntityQueryOptions, int? skip = null, int? take = null)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Gets entities based on the query options.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <returns></returns>
    Task<IResultSet<RtEntity>> GetRtEntitiesByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null);

    /// <summary>
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task<IResultSet<TEntity>> GetRtEntitiesByTypeAsync<TEntity>(IOctoSession session,
        RtEntityQueryOptions rtEntityQueryOptions,
        int? skip = null, int? take = null) where TEntity : RtEntity, new();

    /// <summary>
    /// Gets associations for a runtime entity
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtEntityId">Runtime entity identifier to get associations for</param>
    /// <param name="associationExtendedQueryOptions">Options of the association query</param>
    /// <returns>Result set with available associations</returns>
    Task<IResultSet<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        RtEntityId rtEntityId, RtAssociationExtendedQueryOptions associationExtendedQueryOptions);

    /// <summary>
    ///     Gets associations for a runtime entity.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtEntityIds">Runtime entity identifiers to get associations for</param>
    /// <param name="associationExtendedQueryOptions">Options of the association query</param>
    /// <returns>Result set with available associations</returns>
    Task<IMultipleOriginResultSet<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        IEnumerable<RtEntityId> rtEntityIds, RtAssociationExtendedQueryOptions associationExtendedQueryOptions);

    /// <summary>
    ///     Gets an association by its origin, target and role id.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="originRtEntityId">Runtime id of the origin entity</param>
    /// <param name="targetRtEntityId">Runtime id of the target entity</param>
    /// <param name="ckRoleId">Construction kit role id of the association</param>
    /// <returns></returns>
    Task<RtAssociation?> GetRtAssociationOrDefaultAsync(IOctoSession session, RtEntityId originRtEntityId,
        RtEntityId targetRtEntityId,
        RtCkId<CkAssociationRoleId> ckRoleId);

    /// <summary>
    ///     Returns the data source access object for the given entity type
    /// </summary>
    /// <typeparam name="TEntity"></typeparam>
    /// <returns></returns>
    Task<IQueryable<TEntity>> AsQueryableAsync<TEntity>(IOctoSession? session = null)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Returns the data source access object for the given entity type
    /// </summary>
    /// <typeparam name="TEntity"></typeparam>
    /// <returns></returns>
    IQueryable<TEntity> AsQueryable<TEntity>(IOctoSession? session = null)
        where TEntity : RtEntity, new();

    /// <summary>
    /// Retrieves a graph of runtime entities based on the given type and role id direction pairs.
    /// </summary>
    /// <param name="session"></param>
    /// <param name="ckTypeId"></param>
    /// <param name="rtEntityQueryOptions"></param>
    /// <param name="roleIdDirectionPairs"></param>
    /// <param name="skip"></param>
    /// <param name="take"></param>
    /// <returns></returns>
    Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByTypeAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions rtEntityQueryOptions, ICollection<NavigationPair> roleIdDirectionPairs,
        int? skip = null, int? take = null);

    /// <summary>
    /// Retrieves a graph of runtime entities based on the given runtime identifier and role id direction pairs.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtIds">Object ids of the runtime entities</param>
    /// <param name="rtEntityQueryOptions">Query options for data query</param>
    /// <param name="roleIdDirectionPairs">>Role id direction pairs that are loaded with this request</param>
    /// <param name="skip">Number of items to skip</param>
    /// <param name="take">Number of items to take</param>
    /// <returns>Returns a result set of the given type</returns>
    Task<IResultSet<RtEntityGraphItem>> GetRtEntitiesGraphByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        IReadOnlyList<OctoObjectId> rtIds,
        RtEntityQueryOptions rtEntityQueryOptions, IEnumerable<NavigationPair> roleIdDirectionPairs, int? skip = null,
        int? take = null);

    #endregion Data query (simple)

    #region Transient data handling

    /// <summary>
    ///     Creates an instance of a runtime association
    /// </summary>
    /// <param name="originRtEntityId">Runtime id of the origin entity</param>
    /// <param name="ckRoleId">Construction kit role id of the association</param>
    /// <param name="targetRtEntityId">Runtime id of the target entity</param>
    /// <returns>A transient version of a role, need to be stored.</returns>
    RtAssociation CreateTransientRtAssociation(RtEntityId originRtEntityId, RtCkId<CkAssociationRoleId> ckRoleId,
        RtEntityId targetRtEntityId);

    /// <summary>
    ///     Creates an instance of a runtime entity
    /// </summary>
    /// <param name="rtCkTypeId">The model version independent construction kit type id</param>
    /// <returns>Instance of the given construction kit type</returns>
    Task<RtEntity> CreateTransientRtEntityByRtCkIdAsync(RtCkId<CkTypeId> rtCkTypeId);

    /// <summary>
    /// Creates an instance of a runtime entity
    /// </summary>
    /// <param name="ckTypeId">The model version specific construction kit type id</param>
    /// <returns>Instance of the given construction kit type</returns>
    Task<RtEntity> CreateTransientRtEntityAsync(CkId<CkTypeId> ckTypeId);

    /// <summary>
    ///     Creates a typed version of a runtime entity
    /// </summary>
    /// <typeparam name="TEntity">Type derived from RtEntity</typeparam>
    /// <returns>Instance of the given construction kit type</returns>
    Task<TEntity> CreateTransientRtEntityAsync<TEntity>() where TEntity : RtEntity, new();

    #endregion

    #region Modification (simple)

    /// <summary>
    ///     Inserts a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntity">Object to insert</param>
    /// <returns></returns>
    Task InsertOneRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, RtEntity rtEntity);

    /// <summary>
    ///     Inserts a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtEntity">Object to insert</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task InsertOneRtEntityAsync<TEntity>(IOctoSession session, TEntity rtEntity) where TEntity : RtEntity, new();

    /// <summary>
    ///     Inserts multiple runtime entities
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtEntities">Objects to insert</param>
    /// <returns></returns>
    Task InsertManyRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, ICollection<RtEntity> rtEntities);

    /// <summary>
    ///     Inserts multiple runtime entities
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtEntities">Objects to insert</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task InsertManyRtEntityAsync<TEntity>(IOctoSession session, ICollection<TEntity> rtEntities)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Replace a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <returns></returns>
    Task ReplaceOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity);

    /// <summary>
    ///     Replace a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task ReplaceOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Replace a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="entity">Runtime object that is used as replacement</param>
    /// <returns></returns>
    Task ReplaceOneRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria, RtEntity entity);

    /// <summary>
    ///     Replaces a single runtime entity only if the stored entity still has <paramref name="expectedRtVersion" />
    ///     (optimistic concurrency, AB#7769): the check and the write are one atomic statement, and the stored
    ///     <see cref="RtEntity.RtVersion" /> becomes <c>expectedRtVersion + 1</c>. Typical use: read the entity, change it,
    ///     write it with the <see cref="RtEntity.RtVersion" /> that was read, and retry from the read on conflict.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    /// <exception cref="RtVersionConflictException">
    ///     The entity exists with a different version; nothing was written. A missing entity raises the usual
    ///     not-found error.
    /// </exception>
    /// <returns></returns>
    Task ReplaceOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity, ulong expectedRtVersion);

    /// <summary>
    ///     Replaces a single runtime entity only if the stored entity still has <paramref name="expectedRtVersion" />
    ///     (optimistic concurrency, AB#7769): the check and the write are one atomic statement, and the stored
    ///     <see cref="RtEntity.RtVersion" /> becomes <c>expectedRtVersion + 1</c>. Typical use: read the entity, change it,
    ///     write it with the <see cref="RtEntity.RtVersion" /> that was read, and retry from the read on conflict.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <exception cref="RtVersionConflictException">
    ///     The entity exists with a different version; nothing was written. A missing entity raises the usual
    ///     not-found error.
    /// </exception>
    /// <returns></returns>
    Task ReplaceOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity,
        ulong expectedRtVersion)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Replace a single runtime entity
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="entity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task ReplaceOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria, TEntity entity)
        where TEntity : RtEntity, new();


    /// <summary>
    ///     Updates a single runtime entity. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <returns></returns>
    Task UpdateOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity);

    /// <summary>
    ///     Updates a single runtime entity. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task UpdateOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Updates a single runtime entity. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <returns></returns>
    Task UpdateOneRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria, RtEntity rtEntity);

    /// <summary>
    ///     Updates a single runtime entity only if the stored entity still has <paramref name="expectedRtVersion" />
    ///     (optimistic concurrency, AB#7769): the check and the write are one atomic statement, and the stored
    ///     <see cref="RtEntity.RtVersion" /> becomes <c>expectedRtVersion + 1</c>. Typical use: read the entity, change it,
    ///     write it with the <see cref="RtEntity.RtVersion" /> that was read, and retry from the read on conflict.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that carries the attributes to update</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    /// <exception cref="RtVersionConflictException">
    ///     The entity exists with a different version; nothing was written. A missing entity raises the usual
    ///     not-found error.
    /// </exception>
    /// <returns></returns>
    Task UpdateOneRtEntityByIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        RtEntity rtEntity, ulong expectedRtVersion);

    /// <summary>
    ///     Updates a single runtime entity only if the stored entity still has <paramref name="expectedRtVersion" />
    ///     (optimistic concurrency, AB#7769): the check and the write are one atomic statement, and the stored
    ///     <see cref="RtEntity.RtVersion" /> becomes <c>expectedRtVersion + 1</c>. Typical use: read the entity, change it,
    ///     write it with the <see cref="RtEntity.RtVersion" /> that was read, and retry from the read on conflict.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="rtEntity">Runtime object that carries the attributes to update</param>
    /// <param name="expectedRtVersion">The <see cref="RtEntity.RtVersion" /> the caller read</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <exception cref="RtVersionConflictException">
    ///     The entity exists with a different version; nothing was written. A missing entity raises the usual
    ///     not-found error.
    /// </exception>
    /// <returns></returns>
    Task UpdateOneRtEntityByIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId, TEntity rtEntity,
        ulong expectedRtVersion)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Updates a single runtime entity. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task UpdateOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        TEntity rtEntity)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Updates a multiple runtime entities. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <returns></returns>
    Task UpdateManyRtEntityAsync(IOctoSession session, FieldFilterCriteria fieldFilterCriteria, RtEntity rtEntity);

    /// <summary>
    ///     Updates multiple runtime entities. Only attributes of the entity that are set in the update object are updated.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="rtEntity">Runtime object that is used as replacement</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task UpdateManyRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        TEntity rtEntity)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Deletes a single runtime entity by its runtime id
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="rtId">Runtime identifier of the entity</param>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <returns></returns>
    Task DeleteOneRtEntityByRtIdAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId,
        DeleteOptions deleteOptions);

    /// <summary>
    ///     Deletes a single runtime entity by its runtime id
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtId">Runtime object id</param>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task DeleteOneRtEntityByRtIdAsync<TEntity>(IOctoSession session, OctoObjectId rtId,
        DeleteOptions deleteOptions)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Deletes a single runtime entity by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <returns></returns>
    Task DeleteOneRtEntityAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions);

    /// <summary>
    ///     Deletes a single runtime entity by the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <returns></returns>
    Task DeleteOneRtEntityAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions)
        where TEntity : RtEntity, new();

    /// <summary>
    ///     Deletes all entities with the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="ckTypeId">Construction kit type id</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <returns></returns>
    Task DeleteManyRtEntitiesAsync(IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions);

    /// <summary>
    ///     Deletes all entities with the given filter options
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fieldFilterCriteria">Object that contains the filter criteria</param>
    /// <typeparam name="TEntity">The type of entity derived from <see cref="RtEntity" /></typeparam>
    /// <param name="deleteOptions">Option to control the delete operation</param>
    /// <returns></returns>
    Task DeleteManyRtEntitiesAsync<TEntity>(IOctoSession session, FieldFilterCriteria fieldFilterCriteria,
        DeleteOptions deleteOptions)
        where TEntity : RtEntity, new();

    #endregion Modification (simple)

    #region Modification (bulk)

    /// <summary>
    ///     Applies changes to the runtime repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="entityUpdateInfoList">List of runtime entity updates</param>
    /// <param name="associationUpdateInfoList">List of runtime association updates</param>
    /// <param name="operationResult">Result of the operation</param>
    /// <returns></returns>
    Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList, OperationResult operationResult);

    /// <summary>
    ///     Applies changes to the runtime repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="entityUpdateInfoList">List of runtime entity updates</param>
    /// <param name="associationUpdateInfoList">List of runtime association updates</param>
    /// <param name="deleteOptions">The default delete operation when there are entities to delete</param>
    /// <param name="operationResult">Result of the operation</param>
    /// <returns></returns>
    Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        DeleteOptions deleteOptions,
        OperationResult operationResult);

    /// <summary>
    ///     Applies changes to the runtime repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="associationUpdateInfoList">List of runtime association updates</param>
    /// <param name="operationResult">Result of the operation</param>
    /// <returns></returns>
    Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        OperationResult operationResult);

    /// <summary>
    ///     Applies changes to the runtime repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="entityUpdateInfoList">List of runtime entity updates</param>
    /// <param name="operationResult">Result of the operation</param>
    /// <returns></returns>
    Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        OperationResult operationResult);

    /// <summary>
    ///     Applies changes to the runtime repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="entityUpdateInfoList">List of runtime entity updates</param>
    /// <param name="deleteOptions">The default delete operation when there are entities to delete</param>
    /// <param name="operationResult">Result of the operation</param>
    /// <returns></returns>
    Task ApplyChangesAsync(IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        DeleteOptions deleteOptions,
        OperationResult operationResult);

    #endregion Modification (bulk)

    #region Large Binaries

    /// <summary>
    /// Uploads a file to be cached in the repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="filename">Filename of the file</param>
    /// <param name="contentType">Content type of the file</param>
    /// <param name="expiryDateTime">Expiry date time of the file</param>
    /// <param name="stream">Binary stream of the file</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns></returns>
    Task<OctoObjectId> UploadTemporaryLargeBinaryAsync(IOctoSession session, string filename, string contentType,
        DateTime expiryDateTime, Stream stream,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces a cached large binary file in the repository based on the file name
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="filename">Filename of the file</param>
    /// <param name="contentType">Content type of the file</param>
    /// <param name="stream">Stream of the file</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns>Object id of the large binary</returns>
    Task<OctoObjectId> ReplaceTemporaryLargeBinaryAsync(IOctoSession session, string filename, string contentType,
        Stream stream,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a large binary file from the repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="largeBinaryId">Object id of the large binary</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns></returns>
    Task DeleteTemporaryLargeBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all expired temporary large binaries from the repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="expiryDateTime">Expiry date time to filter expired binaries</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns></returns>
    Task DeleteExpiredTemporaryLargeBinariesAsync(IOctoSession session, DateTime expiryDateTime,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes all temporary large binaries from the repository
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns></returns>
    Task DeleteAllTemporaryLargeBinariesAsync(IOctoSession session, CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads a large binary file from the repository based on the large binary id
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="largeBinaryId">Object id of the large binary</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns>Handler for the download stream</returns>
    Task<IDownloadStreamHandler> DownloadLargeBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    ///     Gets the metadata of a large binary regardless of its binary type (AB#4985), including the
    ///     owning entity id stamped at upload time.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="largeBinaryId">Object id of the large binary</param>
    /// <param name="cancellationToken">An optional cancellation token</param>
    /// <returns>Binary info including the owning entity id, or null when the binary does not exist</returns>
    Task<IBinaryInfo?> GetLargeBinaryInfoAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a large binary file from the repository based on the large binary id
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="binaryId">Object id of the large binary</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Binary info of the file including size, content type, etc.</returns>
    Task<IBinaryInfo?> GetTemporaryLargeBinaryAsync(IOctoSession session, OctoObjectId binaryId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a large binary file from the repository based on the filename and binary type
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="fileName">Filename of the file</param>
    /// <param name="cancellationToken">Optional cancellation token</param>
    /// <returns>Binary info of the file including size, content type, etc.</returns>
    Task<IBinaryInfo?> GetTemporaryLargeBinaryAsync(IOctoSession session, string fileName,
        CancellationToken cancellationToken = default);

    #endregion Large Binaries

    #region Advanced functionality

    /// <summary>
    /// Imports a list of runtime entities in bulk.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtEntityList">List of runtime entities to import</param>
    /// <param name="options">Bulk operation options for the import</param>
    /// <returns>Aggregated result of the bulk import operation</returns>
    Task<AggregatedBulkImportResult>
        BulkInsertRtEntitiesAsync(IOctoSession session, IEnumerable<RtEntity> rtEntityList,
            BulkOperationOptions options);

    /// <summary>
    /// Imports a list of runtime entities in bulk.
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="rtAssociations">List of runtime associations to import</param>
    /// <param name="options">Bulk operation options for the import</param>
    /// <returns>Aggregated result of the bulk import operation</returns>
    Task<IBulkImportResult> BulkRtAssociationsAsync(IOctoSession session, IEnumerable<RtAssociation> rtAssociations,
        BulkOperationOptions options);

    /// <summary>
    /// Deletes association edges by their association ids, bypassing the graph rule engine.
    /// Intended for the bulk import path only, which owns the consistency of what it writes
    /// (e.g. replacing the stale edge of a to-one role before upserting the imported one).
    /// </summary>
    /// <param name="session">Session object for transaction handling</param>
    /// <param name="associationIds">Ids (<see cref="RtAssociation.AssociationId"/>) of the edges to delete</param>
    Task DeleteRtAssociationsByIdAsync(IOctoSession session, IEnumerable<OctoObjectId> associationIds);

    #endregion Advanced functionality

    /// <summary>
    /// Gets the construction kit type graph from the cache service
    /// </summary>
    /// <param name="ckTypeId">The ck type id</param>
    /// <returns></returns>
    /// <exception cref="RuntimeRepositoryException">CkTypeId does not exist in cache</exception>
    Task<CkTypeGraph> GetCkTypeGraphAsync(RtCkId<CkTypeId> ckTypeId);

    #region Migration support

    /// <summary>
    /// Gets all entities of the specified type without requiring the type to exist in the CK cache.
    /// This is used during CK model migrations when the source type may have been removed from the current schema
    /// (e.g., a type was renamed but the data migration was not yet executed).
    /// First checks the type's own collection, then searches all RtEntity collections for derived types
    /// that share a parent collection.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtCkTypeId">The CK type id to query (may not exist in current CK cache)</param>
    /// <returns>
    /// A tuple of (Entities, IsSharedCollection):
    /// - Entities: List of entities found
    /// - IsSharedCollection: True if entities were found in a shared parent collection (derived type),
    ///   false if found in the type's own collection (root type). When true, use in-place ckTypeId update
    ///   instead of Delete+Insert.
    /// </returns>
    Task<(IReadOnlyList<RtEntity> Entities, bool IsSharedCollection)> GetRtEntitiesByTypeForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId);

    /// <summary>
    /// Deletes an entity from a type-specific collection without requiring the type to exist in the CK cache.
    /// This is used during CK model migrations when the source type may have been removed from the current schema.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtCkTypeId">The CK type id of the entity's collection (may not exist in current CK cache)</param>
    /// <param name="rtId">The runtime object id of the entity to delete</param>
    Task DeleteOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, OctoObjectId rtId);

    /// <summary>
    /// Inserts an entity into a type-specific collection without requiring the type to exist in the CK cache.
    /// This is used during CK model migrations when the target type may not yet be loaded in the CK cache.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtCkTypeId">The CK type id of the target collection (may not exist in current CK cache)</param>
    /// <param name="rtEntity">The entity to insert</param>
    /// <remarks>
    ///     AB#5532: this path bypasses the Secret write step of the regular mutation path. Callers run the
    ///     entity through <c>ISecretWriteNormalizer</c> (Runtime.Engine) first - the CK migration service
    ///     does - so Secret slots hold only <c>null</c> or an <c>RtSecretValue</c> (<c>Protected</c>, or
    ///     <c>LegacyPlaintext</c> on hosts without keys). Implementations persist those through the Secret
    ///     serializer (AB#5533) and must refuse <c>RtSecretValueState.Pending</c>.
    /// </remarks>
    Task InsertOneRtEntityForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> rtCkTypeId, RtEntity rtEntity);

    /// <summary>
    /// Updates the ckTypeId field of an entity in-place without moving it between collections.
    /// This is used during CK model migrations for derived types that share a parent collection.
    /// When the source and target types share the same root collection, no Delete+Insert is needed.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtId">The runtime object id of the entity to update</param>
    /// <param name="newCkTypeId">The new CK type id to set</param>
    Task UpdateCkTypeIdForMigrationAsync(
        IOctoSession session, OctoObjectId rtId, RtCkId<CkTypeId> newCkTypeId);

    /// <summary>
    /// Updates all associations that reference the old CK type id (in originCkTypeId or targetCkTypeId)
    /// to use the new CK type id. This must be called after a ChangeCkType migration to keep
    /// associations consistent with the renamed entities.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="oldCkTypeId">The old CK type id to find in associations</param>
    /// <param name="newCkTypeId">The new CK type id to replace with</param>
    /// <returns>The number of associations updated</returns>
    Task<int> UpdateAssociationCkTypeIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkTypeId> oldCkTypeId, RtCkId<CkTypeId> newCkTypeId);

    /// <summary>
    /// Rewrites the persisted <c>associationRoleId</c> of every stored edge that still carries
    /// <paramref name="oldRoleId" /> so that it carries <paramref name="newRoleId" /> instead.
    /// Renaming an association role in a CK model is a Major change and the role id is stored on
    /// every edge, so without this rewrite every existing edge of the old role is orphaned: the
    /// model no longer defines the role the data refers to, and the navigation silently returns
    /// nothing. No other migration transform touches the role id.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="oldRoleId">The association role id to find</param>
    /// <param name="newRoleId">The association role id to replace it with</param>
    /// <returns>The number of associations updated</returns>
    Task<int> UpdateAssociationRoleIdsForMigrationAsync(
        IOctoSession session, RtCkId<CkAssociationRoleId> oldRoleId, RtCkId<CkAssociationRoleId> newRoleId);

    /// <summary>
    /// Drops the collection for the specified type if it is empty.
    /// This is used during CK model migrations after a ChangeCkType transform to clean up
    /// the now-empty source collection.
    /// </summary>
    /// <param name="rtCkTypeId">The CK type id whose collection should be dropped</param>
    /// <returns>True if the collection was dropped, false if it was not empty or does not exist</returns>
    Task<bool> DropCollectionIfEmptyForMigrationAsync(RtCkId<CkTypeId> rtCkTypeId);

    /// <summary>
    /// Rewrites a single attribute value on an existing entity without going through the CK
    /// cache. Used by CK model migrations whose transform changes the shape of an attribute
    /// (e.g. <c>WrapScalarInRecord</c>) — the cache-bound
    /// <see cref="UpdateOneRtEntityByIdAsync(IOctoSession, RtCkId{CkTypeId}, OctoObjectId, RtEntity)"/>
    /// path would validate the value against the *new* CK schema, which the migration is the
    /// very thing that brings the runtime data into. Implementations must touch only the
    /// specified attribute and leave the rest of the document — including associations,
    /// timestamps, version counters and other attribute slots — untouched. The
    /// <c>rtChangedDateTime</c> field is updated as part of the rewrite so downstream
    /// change-detection still sees the entity as modified.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtCkTypeId">The CK type id of the entity's collection (may not exist in current CK cache)</param>
    /// <param name="rtId">The runtime object id of the entity to rewrite</param>
    /// <param name="attributeId">The CK attribute id of the slot to overwrite</param>
    /// <param name="newValue">The new value to assign to the slot</param>
    /// <remarks>
    ///     AB#5532: callers normalise Secret values first (<c>ISecretWriteNormalizer.NormalizeAttributeValue</c>);
    ///     the secret sweep (<c>ISecretMaintenanceService</c>) writes through this method too. The value of a
    ///     Secret slot is <c>null</c>, an <c>RtSecretValue</c> (<c>Protected</c> → BSON sub-document
    ///     <c>{ _t: "OctoSecret", e: ... }</c>, <c>LegacyPlaintext</c> → the string unchanged), a plain
    ///     <see cref="string" /> (only the emergency <c>Decrypt</c> sweep), or a record (array) whose Secret
    ///     sub-values follow the same rules. Implementations (AB#5533) must refuse
    ///     <c>RtSecretValueState.Pending</c>.
    /// </remarks>
    Task RewriteAttributeValueForMigrationAsync(
        IOctoSession session,
        RtCkId<CkTypeId> rtCkTypeId,
        OctoObjectId rtId,
        string attributeId,
        object? newValue);

    /// <summary>
    ///     Conditional variant of
    ///     <see cref="RewriteAttributeValueForMigrationAsync(IOctoSession, RtCkId{CkTypeId}, OctoObjectId, string, object?)" />
    ///     (compare-and-swap, AB#5532): the slot is rewritten only when the value stored right now still
    ///     equals <paramref name="expectedValue" />, the value the caller read before it computed
    ///     <paramref name="newValue" />. A caller that reads an entity, transforms an attribute and writes
    ///     it back (the secret sweep) would otherwise overwrite a value changed in between with a
    ///     transformation of the old one.
    /// </summary>
    /// <param name="session">The session object</param>
    /// <param name="rtCkTypeId">The CK type id of the entity's collection (may not exist in current CK cache)</param>
    /// <param name="rtId">The runtime object id of the entity to rewrite</param>
    /// <param name="attributeId">The CK attribute id of the slot to overwrite</param>
    /// <param name="expectedValue">
    ///     The value the caller read; <c>null</c> matches a null or missing slot. Compared with
    ///     <see cref="Secrets.StoredAttributeValueComparer" />: a protected secret by its envelope, a legacy
    ///     secret by its text, a record (array) as a whole.
    /// </param>
    /// <param name="newValue">The new value to assign to the slot (same rules as the unconditional rewrite)</param>
    /// <returns>
    ///     <c>true</c> when the slot was rewritten; <c>false</c> when the stored value no longer equals
    ///     <paramref name="expectedValue" /> or the entity no longer exists - nothing was written.
    /// </returns>
    /// <remarks>
    ///     The default implementation throws <see cref="NotSupportedException" />, like the unconditional
    ///     rewrite on repositories without CK-cache-free write support.
    ///     <paramref name="rtCkTypeId" /> is the entity's own (concrete) type: implementations must find the
    ///     entity where it is actually stored - an entity of a derived type lives in the storage of its
    ///     collection root (e.g. every <c>System.Communication/*Configuration</c> in the one of
    ///     <c>System/Configuration</c>) - and must not answer <c>false</c> merely because they looked in the
    ///     wrong place (AB#5533: the sweep reported every such value as "modified concurrently").
    /// </remarks>
    Task<bool> RewriteAttributeValueIfUnchangedForMigrationAsync(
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

    #endregion Migration support
}