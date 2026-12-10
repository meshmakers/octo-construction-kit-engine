using System.Linq.Expressions;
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

        if (options.Take > 0)
        {
            return await GetRtAssociationPagesAsync(session, rtEntityIds, options, entityGroups, inbound, outbound)
                .ConfigureAwait(false);
        }

        // Without a positive take every matching record is loaded: the callers that need all associations of the origins.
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

    // The item form with a page (take > 0): every origin loads at most skip + take records, the total is counted on the
    // server. For GraphDirections.Any the page runs over the inbound records first and then the outbound ones (as the
    // form without take does), so the outbound limit of an origin is what its inbound records left of skip + take.
    private async Task<IMultipleOriginResultSet<RtAssociation>> GetRtAssociationPagesAsync(IOctoSession session,
        ICollection<RtEntityId> rtEntityIds, RtAssociationExtendedQueryOptions options,
        List<(RtCkId<CkTypeId> CkTypeId, List<OctoObjectId> RtIds)> entityGroups, bool inbound, bool outbound)
    {
        var take = options.Take!.Value;
        var skip = options.Skip ?? 0;
        var limit = (int)Math.Min(int.MaxValue, (long)Math.Max(0, skip) + take);

        var results = rtEntityIds.ToDictionary(id => id,
            _ => new ResultSet<RtAssociation>([], 0, null, null));
        foreach (var (ckTypeId, rtIds) in entityGroups)
        {
            var origins = rtIds.Distinct().ToList();
            IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> inboundPages = EmptyPages;
            IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> outboundPages = EmptyPages;
            if (inbound)
            {
                inboundPages = await GetRtAssociationParentPagesAsync(session,
                    InboundFilter(options, ckTypeId, rtIds), RtAssociationParentKey.Target,
                    origins.ToDictionary(id => id, _ => limit)).ConfigureAwait(false);
            }

            if (outbound)
            {
                outboundPages = await GetRtAssociationParentPagesAsync(session,
                    OutboundFilter(options, ckTypeId, rtIds), RtAssociationParentKey.Origin,
                    origins.ToDictionary(id => id, id => limit - LoadedCount(inboundPages, id, limit)))
                    .ConfigureAwait(false);
            }

            foreach (var rtId in origins)
            {
                var inboundPage = inboundPages.GetValueOrDefault(rtId);
                var outboundPage = outboundPages.GetValueOrDefault(rtId);
                var inboundItems = (inboundPage?.Items ?? []).Take(limit).ToList();
                var items = inboundItems
                    .Concat((outboundPage?.Items ?? []).Take(limit - inboundItems.Count))
                    .ToList();
                var resultSet = new ResultSet<RtAssociation>(items,
                    (inboundPage?.TotalCount ?? 0) + (outboundPage?.TotalCount ?? 0), null, null);
                if (options.Skip.HasValue)
                {
                    resultSet.Skip(options.Skip.Value);
                }

                resultSet.Take(take);
                results[new RtEntityId(ckTypeId, rtId)] = resultSet;
            }
        }

        return new AssociationMultipleOriginResultSet(results);
    }

    private static readonly IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> EmptyPages =
        new Dictionary<OctoObjectId, RtAssociationParentPage>();

    private static int LoadedCount(IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> pages,
        OctoObjectId rtId, int limit) =>
        pages.TryGetValue(rtId, out var page) ? Math.Min(limit, page.Items.Count) : 0;

    /// <summary>
    ///     Returns, for one CK type and one direction, the total of the matching association records of every parent and
    ///     its first records: at most <paramref name="limits" />[parent] of them (0: the total only). A parent without a
    ///     matching record may be missing from the result. The records of a parent keep the order of the store; the item
    ///     form of <see cref="GetRtAssociationsAsync(IOctoSession, IEnumerable{RtEntityId}, RtAssociationExtendedQueryOptions)" />
    ///     pages over them.
    /// </summary>
    /// <remarks>
    ///     The base implementation enumerates every matching record and keeps the first ones of each parent. A data source
    ///     whose store can limit the records per parent on the server overrides it, with one read per call.
    /// </remarks>
    /// <param name="session">The session object</param>
    /// <param name="filter">The records of the call: one CK type, one direction and the filters of the query options</param>
    /// <param name="parentKey">Which end of a record is its parent: the target (inbound) or the origin (outbound)</param>
    /// <param name="limits">The parents of the call with the number of records to return for each</param>
    /// <returns>Per parent, the total and the first records</returns>
    protected virtual async Task<IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage>>
        GetRtAssociationParentPagesAsync(IOctoSession session, Expression<Func<RtAssociation, bool>> filter,
            RtAssociationParentKey parentKey, IReadOnlyDictionary<OctoObjectId, int> limits)
    {
        var queryable = await RtAssociations.AsQueryableAsync(session).ConfigureAwait(false);
        var counts = new Dictionary<OctoObjectId, long>();
        var items = new Dictionary<OctoObjectId, List<RtAssociation>>();
        foreach (var rtAssociation in queryable.Where(filter))
        {
            var parent = parentKey == RtAssociationParentKey.Target ? rtAssociation.TargetRtId : rtAssociation.OriginRtId;
            counts[parent] = counts.GetValueOrDefault(parent) + 1;
            if (!items.TryGetValue(parent, out var list))
            {
                list = [];
                items.Add(parent, list);
            }

            if (list.Count < limits.GetValueOrDefault(parent))
            {
                list.Add(rtAssociation);
            }
        }

        return counts.ToDictionary(kvp => kvp.Key,
            kvp => new RtAssociationParentPage(kvp.Value, items[kvp.Key]));
    }

    // The associations whose target is one of the given entities of one CK type, filtered by the options.
    private static IQueryable<RtAssociation> InboundAssociations(IQueryable<RtAssociation> queryable,
        RtAssociationExtendedQueryOptions options, RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds) =>
        queryable.Where(InboundFilter(options, ckTypeId, rtIds));

    private static Expression<Func<RtAssociation, bool>> InboundFilter(RtAssociationExtendedQueryOptions options,
        RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds)
    {
        var includeArchived = options.GlobalFilter?.IncludeArchived ?? false;
        var roleId = options.RoleId;
        var relatedRtCkTypeId = options.RelatedRtCkTypeId;
        var relatedRtId = options.RelatedRtId;
        return x =>
            (includeArchived || x.RtState != RtState.Archived) &&
            (roleId == null || x.AssociationRoleId == roleId) &&
            (relatedRtCkTypeId == null || x.OriginCkTypeId == relatedRtCkTypeId) &&
            (relatedRtId == null || x.OriginRtId == relatedRtId) &&
            x.TargetCkTypeId == ckTypeId &&
            rtIds.Contains(x.TargetRtId);
    }

    // The associations whose origin is one of the given entities of one CK type, filtered by the options.
    private static IQueryable<RtAssociation> OutboundAssociations(IQueryable<RtAssociation> queryable,
        RtAssociationExtendedQueryOptions options, RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds) =>
        queryable.Where(OutboundFilter(options, ckTypeId, rtIds));

    private static Expression<Func<RtAssociation, bool>> OutboundFilter(RtAssociationExtendedQueryOptions options,
        RtCkId<CkTypeId> ckTypeId, List<OctoObjectId> rtIds)
    {
        var includeArchived = options.GlobalFilter?.IncludeArchived ?? false;
        var roleId = options.RoleId;
        var relatedRtCkTypeId = options.RelatedRtCkTypeId;
        var relatedRtId = options.RelatedRtId;
        return x =>
            (includeArchived || x.RtState != RtState.Archived) &&
            (roleId == null || x.AssociationRoleId == roleId) &&
            (relatedRtCkTypeId == null || x.TargetCkTypeId == relatedRtCkTypeId) &&
            (relatedRtId == null || x.TargetRtId == relatedRtId) &&
            x.OriginCkTypeId == ckTypeId &&
            rtIds.Contains(x.OriginRtId);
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