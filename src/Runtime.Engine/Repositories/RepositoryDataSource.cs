using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     Base class for a data source for a repository
/// </summary>
public abstract class RepositoryDataSource : IRepositoryDataSource
{
    /// <inheritdoc />
    public ILinkedBinaryDataSource BinaryDataSource { get; }

    /// <summary>
    ///     Constructor
    /// </summary>
    /// <param name="tenantId"></param>
    /// <param name="linkedBinaryDataSource">The corresponding linked binary data source</param>
    protected RepositoryDataSource(string tenantId, ILinkedBinaryDataSource linkedBinaryDataSource)
    {
        BinaryDataSource = linkedBinaryDataSource;
        TenantId = tenantId;
    }

    /// <inheritdoc />
    public string TenantId { get; }

    /// <inheritdoc />
    public abstract IDataSourceCollection<OctoObjectId, TEntity> GetRtCollection<TEntity>(CkTypeGraph ckTypeGraph)
        where TEntity : RtEntity, new();

    /// <inheritdoc />
    public abstract IDataSourceCollection<OctoObjectId, RtAssociation> RtAssociations { get; }

    /// <inheritdoc />
    public Task<IMultipleOriginResultSet<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        IEnumerable<RtEntityId> rtEntityIds, RtAssociationExtendedQueryOptions associationExtendedQueryOptions)
    {
        return GetRtAssociationsInternalAsync(session, rtEntityIds.ToList(), associationExtendedQueryOptions);
    }


    private async Task<IMultipleOriginResultSet<RtAssociation>> GetRtAssociationsInternalAsync(IOctoSession session,
        ICollection<RtEntityId> rtEntityIds,
        RtAssociationExtendedQueryOptions options)
    {
        var queryable = await RtAssociations.AsQueryableAsync(session).ConfigureAwait(false);

        // Group entity IDs by CkTypeId to generate efficient $in queries instead of $anyElementTrue/$map.
        // This allows MongoDB to use indexes on (targetCkTypeId, targetRtId) and (originCkTypeId, originRtId).
        var entityGroups = rtEntityIds.GroupBy(e => e.CkTypeId)
            .Select(g => (CkTypeId: g.Key, RtIds: g.Select(e => e.RtId).ToList()))
            .ToList();
        var inbound = options.Direction is GraphDirections.Any or GraphDirections.Inbound;
        var outbound = options.Direction is GraphDirections.Any or GraphDirections.Outbound;

        if (options.Take == 0)
        {
            // Count-only form (take 0): the total of every origin is counted on the server, no association document
            // is loaded. The totals equal the item path's (inbound and outbound summed for GraphDirections.Any).
            var counts = rtEntityIds.ToDictionary(id => id, _ => 0L);
            foreach (var (ckTypeId, rtIds) in entityGroups)
            {
                if (inbound)
                {
                    foreach (var row in InboundAssociations(queryable, options, ckTypeId, rtIds)
                                 .GroupBy(x => x.TargetRtId)
                                 .Select(g => new { RtId = g.Key, Count = g.Count() }))
                    {
                        AddCount(counts, new RtEntityId(ckTypeId, row.RtId), row.Count);
                    }
                }

                if (outbound)
                {
                    foreach (var row in OutboundAssociations(queryable, options, ckTypeId, rtIds)
                                 .GroupBy(x => x.OriginRtId)
                                 .Select(g => new { RtId = g.Key, Count = g.Count() }))
                    {
                        AddCount(counts, new RtEntityId(ckTypeId, row.RtId), row.Count);
                    }
                }
            }

            return new AssociationMultipleOriginResultSet(counts.ToDictionary(kvp => kvp.Key,
                kvp => new ResultSet<RtAssociation>([], kvp.Value, null, null)));
        }

        var associations = new Dictionary<RtEntityId, List<RtAssociation>>();
        foreach (var rtEntityId in rtEntityIds)
        {
            associations.Add(rtEntityId, []);
        }

        foreach (var (ckTypeId, rtIds) in entityGroups)
        {
            if (inbound)
            {
                foreach (var rtAssociation in InboundAssociations(queryable, options, ckTypeId, rtIds))
                {
                    AddAssociation(associations,
                        new RtEntityId(rtAssociation.TargetCkTypeId, rtAssociation.TargetRtId), rtAssociation);
                }
            }

            if (outbound)
            {
                foreach (var rtAssociation in OutboundAssociations(queryable, options, ckTypeId, rtIds))
                {
                    AddAssociation(associations,
                        new RtEntityId(rtAssociation.OriginCkTypeId, rtAssociation.OriginRtId), rtAssociation);
                }
            }
        }

        var multipleResult =
            associations.ToDictionary(kvp => kvp.Key,
                kvp => new ResultSet<RtAssociation>(kvp.Value, kvp.Value.Count, null, null));
        if (options.Skip.HasValue)
        {
            foreach (var resultSetValue in multipleResult.Values)
            {
                resultSetValue.Skip(options.Skip.Value);
            }
        }

        if (options.Take.HasValue)
        {
            foreach (var resultSetValue in multipleResult.Values)
            {
                resultSetValue.Take(options.Take.Value);
            }
        }

        return new AssociationMultipleOriginResultSet(multipleResult);
    }

    // The associations whose target is one of the given entities of one CK type, filtered by the options.
    private static IQueryable<RtAssociation> InboundAssociations(IQueryable<RtAssociation> queryable,
        RtAssociationExtendedQueryOptions options, RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds)
    {
        var includeArchived = options.GlobalFilter?.IncludeArchived ?? false;
        var roleId = options.RoleId;
        var relatedRtCkTypeId = options.RelatedRtCkTypeId;
        var relatedRtId = options.RelatedRtId;
        return queryable.Where(x =>
            (includeArchived || x.RtState != RtState.Archived) &&
            (roleId == null || x.AssociationRoleId == roleId) &&
            (relatedRtCkTypeId == null || x.OriginCkTypeId == relatedRtCkTypeId) &&
            (relatedRtId == null || x.OriginRtId == relatedRtId) &&
            x.TargetCkTypeId == ckTypeId &&
            rtIds.Contains(x.TargetRtId));
    }

    // The associations whose origin is one of the given entities of one CK type, filtered by the options.
    private static IQueryable<RtAssociation> OutboundAssociations(IQueryable<RtAssociation> queryable,
        RtAssociationExtendedQueryOptions options, RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds)
    {
        var includeArchived = options.GlobalFilter?.IncludeArchived ?? false;
        var roleId = options.RoleId;
        var relatedRtCkTypeId = options.RelatedRtCkTypeId;
        var relatedRtId = options.RelatedRtId;
        return queryable.Where(x =>
            (includeArchived || x.RtState != RtState.Archived) &&
            (roleId == null || x.AssociationRoleId == roleId) &&
            (relatedRtCkTypeId == null || x.TargetCkTypeId == relatedRtCkTypeId) &&
            (relatedRtId == null || x.TargetRtId == relatedRtId) &&
            x.OriginCkTypeId == ckTypeId &&
            rtIds.Contains(x.OriginRtId));
    }

    private static void AddAssociation(Dictionary<RtEntityId, List<RtAssociation>> associations, RtEntityId rtEntityId,
        RtAssociation rtAssociation)
    {
        if (!associations.TryGetValue(rtEntityId, out var list))
        {
            associations.Add(rtEntityId, [rtAssociation]);
        }
        else
        {
            list.Add(rtAssociation);
        }
    }

    private static void AddCount(Dictionary<RtEntityId, long> counts, RtEntityId rtEntityId, long count)
    {
        counts[rtEntityId] = counts.GetValueOrDefault(rtEntityId) + count;
    }


    /// <inheritdoc />
    public abstract Task<IReadOnlyList<RtAssociationsMultiplicityResult>> GetRtAssociationsMultiplicityAsync(
        IOctoSession session, IEnumerable<RtEntityRoleIdDirectionPair> entityRoleIdDirectionPairs);

    /// <inheritdoc />
    public async Task<RtAssociation?> GetRtAssociationOrDefaultAsync(IOctoSession session, RtEntityId originRtEntityId,
        RtEntityId targetRtEntityId, RtCkId<CkAssociationRoleId> ckRoleId)
    {
        var queryable = await RtAssociations.AsQueryableAsync(session).ConfigureAwait(false);
        return queryable
            .FirstOrDefault(a => a.OriginRtId == originRtEntityId.RtId && a.OriginCkTypeId == originRtEntityId.CkTypeId
                                                                       && a.TargetRtId == targetRtEntityId.RtId &&
                                                                       a.TargetCkTypeId == targetRtEntityId.CkTypeId
                                                                       && a.AssociationRoleId == ckRoleId);
    }

    /// <inheritdoc />
    public abstract Task<IReadOnlyList<RtAssociation>> GetRtAssociationsAsync(IOctoSession session,
        IEnumerable<RtOriginTargetPair> rtOriginTargetPair, RtAssociationBaseQueryOptions associationQueryOptions);

    /// <inheritdoc />
    public RtAssociation CreateTransientRtAssociation(RtEntityId originRtEntityId, RtCkId<CkAssociationRoleId> ckRoleId,
        RtEntityId targetRtEntityId)
    {
        return new RtAssociation
        {
            AssociationId = OctoObjectId.GenerateNewId(),
            AssociationRoleId = ckRoleId,
            OriginCkTypeId = originRtEntityId.CkTypeId,
            OriginRtId = originRtEntityId.RtId,
            TargetCkTypeId = targetRtEntityId.CkTypeId,
            TargetRtId = targetRtEntityId.RtId
        };
    }

    /// <inheritdoc />
    public Task<OctoObjectId> UploadTemporaryBinaryAsync(IOctoSession session, string filename, string contentType,
        DateTime expiryDateTime,
        Stream stream, CancellationToken cancellationToken = default)
    {
        return BinaryDataSource.UploadTemporaryBinaryAsync(session, filename, contentType, expiryDateTime, stream,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<OctoObjectId> ReplaceTemporaryLargeBinaryAsync(IOctoSession session, string filename,
        string contentType, Stream stream,
        CancellationToken cancellationToken = default)
    {
        return BinaryDataSource.ReplaceTemporaryLargeBinaryAsync(session, filename, contentType, stream,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteTemporaryLargeBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        await BinaryDataSource.DeleteTemporaryLargeBinaryAsync(session, largeBinaryId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<IDownloadStreamHandler> DownloadBinaryAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        return BinaryDataSource.DownloadBinaryAsync(session, largeBinaryId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetBinaryInfoAsync(IOctoSession session, OctoObjectId largeBinaryId,
        CancellationToken cancellationToken = default)
    {
        // Despite its historical name, GetFileSystemBinaryAsync is a plain lookup by binary id in
        // both implementations — it serves any binary type.
        return BinaryDataSource.GetFileSystemBinaryAsync(session, largeBinaryId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetTemporaryBinaryAsync(IOctoSession session, OctoObjectId binaryId,
        CancellationToken cancellationToken = default)
    {
        return BinaryDataSource.GetTemporaryBinaryAsync(session, binaryId, cancellationToken);
    }

    /// <inheritdoc />
    public Task<IBinaryInfo?> GetTemporaryBinaryAsync(IOctoSession session, string fileName,
        CancellationToken cancellationToken = default)
    {
        return BinaryDataSource.GetTemporaryBinaryAsync(session, fileName, cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteExpiredTemporaryLargeBinariesAsync(IOctoSession session, DateTime expiryDateTime,
        CancellationToken cancellationToken)
    {
        return BinaryDataSource.DeleteExpiredTemporaryLargeBinariesAsync(session, expiryDateTime, cancellationToken);
    }

    /// <inheritdoc />
    public Task DeleteAllTemporaryLargeBinariesAsync(IOctoSession session, CancellationToken cancellationToken)
    {
        return BinaryDataSource.DeleteAllTemporaryLargeBinariesAsync(session, cancellationToken);
    }
}