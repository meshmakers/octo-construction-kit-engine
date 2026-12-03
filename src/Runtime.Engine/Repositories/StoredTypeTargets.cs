using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Security;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     The stored-type step of every non-system write (AB#10489): a write that targets an existing entity by rtId
///     (update, replace, delete, either end of an association change, a bulk or RT-import upsert) changes it only when
///     the entity is stored as the named type or a type derived from it. Several types share one collection (for
///     example every configuration type under <c>System/Configuration</c>), and the persistence writes by id within
///     that collection, so without this step a caller could name an unguarded sibling type and write an entity of a
///     guarded one. Once it holds, the type write restriction (<c>writeAccess</c>) and the default writer rule, which
///     judge the named type together with every derived type, judge the stored type as well.
/// </summary>
/// <remarks>
///     <list type="bullet">
///         <item>
///             Fail closed: a named type the CK cache does not know, and a stored record without a stored type in a
///             shared collection, count as stored as another type.
///         </item>
///         <item>
///             No read where none can differ: a type whose collection holds no concrete type outside its subtree, and an
///             abstract type above the collection roots (its subtree spans every collection a record of it can be in),
///             cost nothing. A record of a type removed from the model in such a collection carries no restriction the
///             CK cache knows, so nothing can be bypassed through it.
///         </item>
///         <item>A record that does not exist is left to the write path (it answers "not found" itself).</item>
///     </list>
/// </remarks>
internal static class StoredTypeTargets
{
    /// <summary>
    ///     Reads the stored records of <paramref name="rtIds" /> raw (no type, state or permission filter) from the
    ///     collection of <paramref name="addressedTypeGraph" />, by rtId.
    /// </summary>
    internal delegate Task<IReadOnlyDictionary<OctoObjectId, RtEntity>> StoredRecordReader(
        CkTypeGraph addressedTypeGraph, RtCkId<CkTypeId> addressedTypeId, IReadOnlyList<OctoObjectId> rtIds);

    /// <summary>
    ///     The targets of a change set of the write funnel: every update, replace and delete, and both ends of every
    ///     association change, except an end created in the same change set.
    /// </summary>
    internal static List<DataPermissionWriteGuard.NotVisibleChange> CollectWriteTargets(
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList)
    {
        var targets = new List<DataPermissionWriteGuard.NotVisibleChange>();
        foreach (var item in entityUpdateInfoList)
        {
            if (item.ModOption != EntityModOptions.Insert && item.RtId != null)
            {
                targets.Add(new DataPermissionWriteGuard.NotVisibleChange(item.CkTypeId, item.RtId.Value,
                    item.ModOption == EntityModOptions.Delete ? RtDataAction.Delete : RtDataAction.Write));
            }
        }

        var insertedInThisChange = entityUpdateInfoList
            .Where(updateInfo => updateInfo.ModOption == EntityModOptions.Insert)
            // The CreateInsert(ckTypeId, entity) overload leaves RtId empty; the id is the entity's own.
            .Select(updateInfo => (RtId: updateInfo.RtId ?? updateInfo.RtEntity?.RtId, updateInfo.CkTypeId))
            .Where(insertedEntity => insertedEntity.RtId != null)
            .Select(insertedEntity => new RtEntityId(insertedEntity.CkTypeId, insertedEntity.RtId!.Value))
            .ToHashSet();
        foreach (var association in associationUpdateInfoList)
        {
            foreach (var end in new[] { association.Origin, association.Target })
            {
                if (!insertedInThisChange.Contains(end))
                {
                    targets.Add(new DataPermissionWriteGuard.NotVisibleChange(end.CkTypeId, end.RtId,
                        RtDataAction.Write));
                }
            }
        }

        return targets;
    }

    /// <summary>
    ///     The first target of the write funnel whose record is stored as a type outside the named type's subtree, or
    ///     <c>null</c>. The raw reads of the data-permission guard are reused; the others cost one read per named type.
    /// </summary>
    internal static Task<DataPermissionWriteGuard.NotVisibleChange?> FindFirstStoredAsAnotherTypeAsync(
        IOctoSession session, IRepositoryDataSource repositoryDataSource, ICkCacheService ckCacheService,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> entityUpdateInfoList,
        IReadOnlyList<AssociationUpdateInfo> associationUpdateInfoList,
        IReadOnlyDictionary<RtEntityId, RtEntity?> rawReadsOfTheGuard)
    {
        return FindFirstStoredAsAnotherTypeAsync(repositoryDataSource.TenantId, ckCacheService,
            CollectWriteTargets(entityUpdateInfoList, associationUpdateInfoList),
            (addressedTypeGraph, addressedTypeId, rtIds) => ReadStoredRecordsAsync(session,
                repositoryDataSource.GetRtCollection<RtEntity>(addressedTypeGraph), addressedTypeId, rtIds,
                rawReadsOfTheGuard));
    }

    /// <summary>
    ///     The first of <paramref name="targets" /> whose record is stored as a type outside the named type's subtree
    ///     (or cannot be judged, see the class remarks), or <c>null</c> when every target is stored as the named type,
    ///     a type derived from it, or not at all.
    /// </summary>
    /// <param name="tenantId">The tenant</param>
    /// <param name="ckCacheService">The CK cache</param>
    /// <param name="targets">The writes by rtId</param>
    /// <param name="readStoredRecords">Reads the stored records raw</param>
    /// <param name="exactType">
    ///     True for a create or replace (an import or bulk upsert): the type checks judge such a target as exactly the
    ///     named type (a create names the type it creates), so an existing record must be stored as exactly that type,
    ///     not as a type derived from it - otherwise naming a concrete base would replace an entity of a more restricted
    ///     derived type. The record is then read also where the collection holds no type outside the subtree.
    /// </param>
    internal static async Task<DataPermissionWriteGuard.NotVisibleChange?> FindFirstStoredAsAnotherTypeAsync(
        string tenantId, ICkCacheService ckCacheService, IEnumerable<DataPermissionWriteGuard.NotVisibleChange> targets,
        StoredRecordReader readStoredRecords, bool exactType = false)
    {
        foreach (var targetsOfType in targets.GroupBy(target => target.CkTypeId))
        {
            if (!ckCacheService.TryGetRtCkType(tenantId, targetsOfType.Key, out var addressedTypeGraph) ||
                addressedTypeGraph == null)
            {
                // Fail closed: a type the CK cache does not know cannot be judged.
                return targetsOfType.First();
            }

            var hasDerivedTypes = addressedTypeGraph.GetAllDerivedTypes(false).Any();
            if (IsAboveTheCollectionRoots(addressedTypeGraph) ||
                (!(exactType && hasDerivedTypes) &&
                 !StoredTypeMatch.SharesCollectionWithOtherTypes(addressedTypeGraph, ckCacheService, tenantId)))
            {
                continue;
            }

            var storedByRtId = await readStoredRecords(addressedTypeGraph, targetsOfType.Key,
                targetsOfType.Select(target => target.RtId).Distinct().ToList()).ConfigureAwait(false);
            var acceptedTypeNames = exactType
                ? new HashSet<string>(StringComparer.Ordinal)
                    { addressedTypeGraph.CkTypeId.ToRtCkId().SemanticVersionedFullName }
                : StoredTypeMatch.AcceptedStoredTypeNames(addressedTypeGraph);
            var targetOfAnotherType = targetsOfType.FirstOrDefault(target =>
                storedByRtId.TryGetValue(target.RtId, out var storedRecord) &&
                !StoredTypeMatch.IsStoredStrictlyAsAcceptedType(storedRecord, acceptedTypeNames));
            if (targetOfAnotherType != null)
            {
                return targetOfAnotherType;
            }
        }

        return null;
    }

    /// <summary>
    ///     An abstract type above the collection roots (for example <c>System/Entity</c>): it has no collection of its
    ///     own, and every type stored in the collections of its derived roots lies in its subtree.
    /// </summary>
    private static bool IsAboveTheCollectionRoots(CkTypeGraph addressedTypeGraph) =>
        !addressedTypeGraph.IsCollectionRoot && addressedTypeGraph.DefiningCollectionRootCkTypeId == null;

    private static async Task<IReadOnlyDictionary<OctoObjectId, RtEntity>> ReadStoredRecordsAsync(
        IOctoSession session, IDataSourceCollection<OctoObjectId, RtEntity> collection,
        RtCkId<CkTypeId> addressedTypeId, IReadOnlyList<OctoObjectId> rtIds,
        IReadOnlyDictionary<RtEntityId, RtEntity?> rawReadsOfTheGuard)
    {
        var storedByRtId = new Dictionary<OctoObjectId, RtEntity>();
        var unreadRtIds = new List<OctoObjectId>();
        foreach (var rtId in rtIds)
        {
            if (!rawReadsOfTheGuard.TryGetValue(new RtEntityId(addressedTypeId, rtId), out var rawRecord))
            {
                unreadRtIds.Add(rtId);
            }
            else if (rawRecord != null)
            {
                storedByRtId[rtId] = rawRecord;
            }
        }

        if (unreadRtIds.Count == 0)
        {
            return storedByRtId;
        }

        var readRecords = await collection.DocumentsAsync(session, unreadRtIds).ConfigureAwait(false);
        foreach (var readRecord in readRecords)
        {
            storedByRtId.TryAdd(readRecord.RtId, readRecord);
        }

        return storedByRtId;
    }

    /// <summary>Indexes raw records by rtId (the first record of an rtId wins).</summary>
    internal static IReadOnlyDictionary<OctoObjectId, RtEntity> ByRtId(IEnumerable<RtEntity> records)
    {
        var byRtId = new Dictionary<OctoObjectId, RtEntity>();
        foreach (var record in records)
        {
            byRtId.TryAdd(record.RtId, record);
        }

        return byRtId;
    }
}
