using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.Exchange;

/// <summary>
///     Data-permission write rules of a user-initiated RT import. The import runs on a system session, so the
///     repository write funnel (<see cref="DataPermissionWriteGuard" />) never sees the caller; this class applies the same
///     rules (<see cref="DataPermissionRules" />, no second classification) to every bulk before it is written:
///     <list type="bullet">
///         <item>a type the caller may not write (enforced Write Denied) is refused (message 4973);</item>
///         <item>
///             under an owned-only Write grant, a stored record the import would overwrite (read raw by id within the
///             collection root, so also an archived record or one stored as another type) must be stored as the imported
///             type or a derived type and owned by the caller (4973), and the owner value the import writes must be the caller (10106): the declared owner
///             attribute (after the caller-path preserve pass, so an omitted owner keeps the stored one), or for a type
///             without one a foreign <c>RtCreatedBy</c> (a missing one is stamped with the caller, as the funnel stamps
///             an insert);
///         </item>
///         <item>
///             a stored record of a derived type is judged by the stricter of the imported type's and its stored type's
///             access (AB#10108), so an import under a base type cannot overwrite a record its own type protects;
///         </item>
///         <item>
///             a type the caller may write otherwise cannot overwrite a record stored as another type of the same
///             collection root (4973);
///         </item>
///         <item>
///             an association edge is a write of its origin (as in the funnel): the edges the import creates, and the
///             to-one edges it replaces, start at entities of the same bulk, which are decided above; an edge whose
///             origin is not part of the bulk is refused when the caller may not write that origin (Denied type, a
///             record stored as another type, or under an owned-only grant a record of another owner or no stored
///             record at all) (4973);
///         </item>
///         <item>an AuditOnly policy publishes one write-violation audit event per type and refuses nothing.</item>
///     </list>
///     The stored records are read in one raw multi-id read per type and bulk, and only where a decision needs them
///     (owned-only grant, a collection shared with other types, or a derived type with stricter access). A refusal
///     throws before the bulk is written; the import transaction is then aborted, so nothing of the file is committed.
///     When the caller context carries no roles (a producer or queue message that does not pass them) the caller is
///     judged as a caller without roles (fail closed, AB#10108): every type with an enforced write policy is
///     refused, and one warning per protected type names the client and the type (never the subject). The instance exists
///     only for a caller import into a tenant with data policies; system imports (blueprint seeds, migrations) and
///     tenants without policies pay nothing.
/// </summary>
internal sealed class ImportDataPolicyEnforcer
{
    /// <summary>Ids per raw read, so a large bulk does not become one huge id filter.</summary>
    internal const int StoredReadChunkSize = 500;

    private readonly Dictionary<RtCkId<CkTypeId>, DataPermissionRules.TypeAccess> _accessByType = new();
    private readonly IAuditEventSink? _auditEventSink;
    private readonly HashSet<RtCkId<CkTypeId>> _auditedTypes = new();
    private readonly ICkCacheService _ckCacheService;
    private readonly Dictionary<RtCkId<CkTypeId>, bool> _derivedStricterByType = new();
    private readonly ILogger _logger;
    private readonly RtDataPolicyTable _policyTable;
    private readonly bool _rolesKnown;
    private readonly RtSecurityContext _securityContext;
    private readonly string? _subjectId;

    // Service log lines name the caller's client id, never its subject (which may be a user's sub).
    private readonly string _loggedClientId;
    private readonly string _tenantId;
    private readonly HashSet<RtCkId<CkTypeId>> _warnedTypes = new();

    private ImportDataPolicyEnforcer(ILogger logger, ICkCacheService ckCacheService, IAuditEventSink? auditEventSink,
        string tenantId, RtDataPolicyTable policyTable, RtImportCallerContext caller)
    {
        _logger = logger;
        _ckCacheService = ckCacheService;
        _auditEventSink = auditEventSink;
        _tenantId = tenantId;
        _policyTable = policyTable;
        _subjectId = caller.SubjectId;
        _loggedClientId = RtLoggableCaller.ClientName(caller.ClientId);
        _rolesKnown = caller.Roles != null;
        // Null roles are judged as no roles (fail closed): every type with an enforced write policy is then Denied.
        _securityContext = RtSecurityContext.ForUser(caller.SubjectId, caller.Roles ?? [], caller.PrincipalKind)
            .WithClientId(caller.ClientId);
    }

    /// <summary>
    ///     Returns the enforcer of this import, or null when there is nothing to enforce: a system import (no caller
    ///     context) or a tenant without data policies.
    /// </summary>
    internal static async Task<ImportDataPolicyEnforcer?> TryCreateAsync(ILogger logger,
        ICkCacheService ckCacheService, IDataPermissionResolver dataPermissionResolver,
        IAuditEventSink? auditEventSink, IRuntimeRepository runtimeRepository, RtImportCallerContext? caller)
    {
        if (caller == null)
        {
            return null;
        }

        var policyTable = await dataPermissionResolver.GetPolicyTableAsync(runtimeRepository).ConfigureAwait(false);
        if (!policyTable.HasRules)
        {
            return null;
        }

        return new ImportDataPolicyEnforcer(logger, ckCacheService, auditEventSink, runtimeRepository.TenantId,
            policyTable, caller);
    }

    /// <summary>
    ///     Checks one bulk of entities and association edges before it is written. Throws an
    ///     <see cref="ExchangeException" /> that lists every offender of the bulk when a write is refused; may stamp
    ///     <c>RtCreatedBy</c> of new entities of owned-only types without a declared owner attribute.
    /// </summary>
    /// <param name="session">The import session (the stored entities are read on it)</param>
    /// <param name="runtimeRepository">The repository of the target tenant</param>
    /// <param name="entities">The entities of the bulk, as they will be written</param>
    /// <param name="associations">The association edges of the bulk, as they will be written</param>
    internal async Task CheckAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        IReadOnlyCollection<RtEntity> entities, IReadOnlyCollection<RtAssociation> associations)
    {
        var offenders = new List<OperationMessage>();
        foreach (var typeGroup in entities.Where(e => e.CkTypeId != null).GroupBy(e => e.CkTypeId!))
        {
            await CheckTypeAsync(session, runtimeRepository, typeGroup.Key, typeGroup.ToList(), offenders)
                .ConfigureAwait(false);
        }

        await CheckAssociationOriginsAsync(session, runtimeRepository, entities, associations, offenders)
            .ConfigureAwait(false);

        if (offenders.Count == 0)
        {
            return;
        }

        _logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} write(s) not allowed by the data permissions of the caller (client '{ClientId}', roles passed: {RolesKnown})",
            _tenantId, offenders.Count, _loggedClientId, _rolesKnown);
        throw ExchangeException.DataPolicyWriteDenied(offenders);
    }

    private async Task CheckTypeAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyList<RtEntity> entities, List<OperationMessage> offenders)
    {
        var access = AccessOf(ckTypeId);
        if (!_rolesKnown)
        {
            WarnRolesUnknown(ckTypeId, access);
        }

        if (access.EnforcedWrite == RtDataAccessLevel.Denied)
        {
            offenders.AddRange(entities.Select(entity =>
                DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write)));
            return;
        }

        var stored = NeedsStoredRead(ckTypeId, access)
            ? await ReadStoredAsync(session, runtimeRepository, ckTypeId, entities.Select(e => e.RtId))
                .ConfigureAwait(false)
            : null;

        var ownerAttributePath = access.EnforcedWrite == RtDataAccessLevel.OwnedOnly
            ? RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService, _tenantId, ckTypeId)
            : null;
        var auditWrite = access.AuditWrite;

        foreach (var entity in entities)
        {
            RtEntity? storedEntity = null;
            stored?.TryGetValue(entity.RtId, out storedEntity);

            var effectiveWrite = access.EnforcedWrite;
            if (storedEntity != null)
            {
                if (!StoredTypeMatch.IsStoredAs(storedEntity, _ckCacheService, _tenantId, ckTypeId))
                {
                    // The bulk write replaces by id within the collection root: a record of another type is never
                    // the caller's to overwrite through this type.
                    offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write));
                    continue;
                }

                var storedAccess = StoredTypeAccess(storedEntity, ckTypeId);
                if (storedAccess != null)
                {
                    effectiveWrite = Stricter(effectiveWrite, storedAccess.EnforcedWrite);
                    auditWrite = Stricter(auditWrite, storedAccess.AuditWrite);
                }
            }

            switch (effectiveWrite)
            {
                case RtDataAccessLevel.Denied:
                    offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write));
                    break;
                case RtDataAccessLevel.OwnedOnly:
                    CheckOwnedOnly(ckTypeId, entity, storedEntity, ownerAttributePath ??
                        RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService, _tenantId,
                            ckTypeId), offenders);
                    break;
            }
        }

        if (access.EnforcedWrite is RtDataAccessLevel.Open or RtDataAccessLevel.Allowed &&
            auditWrite is RtDataAccessLevel.Denied or RtDataAccessLevel.OwnedOnly &&
            _auditedTypes.Add(ckTypeId))
        {
            await DataPermissionRules.PublishWriteAuditAsync(_auditEventSink, _tenantId, _securityContext,
                ckTypeId, RtDataAction.Write).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Owned-only rule for one entity: the stored record (when there is one) must be owned by the caller, judged with
    ///     the owner path of its own stored type, and the owner value the import writes must be the caller.
    /// </summary>
    private void CheckOwnedOnly(RtCkId<CkTypeId> ckTypeId, RtEntity entity, RtEntity? storedEntity,
        string? ownerAttributePath, List<OperationMessage> offenders)
    {
        if (storedEntity != null && !StoredRecordIsOwnedByCaller(storedEntity, ckTypeId))
        {
            offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write));
            return;
        }

        if (ownerAttributePath != null)
        {
            // An import writes the whole document (Replace semantics). A StringArray owner attribute is an
            // owner set; the import may not change it (a new record lists only the caller, a stored one keeps its set).
            // A declared path that does not resolve to a String or StringArray terminal refuses every import of the
            // type under the owned-only grant (an import always carries the owner attribute; fail closed).
            var ownerKind = RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(_ckCacheService, _tenantId, ckTypeId);
            var allowed = ownerKind switch
            {
                RtOwnerAttributeKind.Set => DataPermissionRules.IncomingOwnerSetIsAllowed(EntityModOptions.Replace,
                    entity, ownerAttributePath,
                    DataPermissionRules.GetStoredOwnerSet(storedEntity, _ckCacheService, _tenantId,
                        ownerAttributePath),
                    _securityContext),
                RtOwnerAttributeKind.Single => DataPermissionRules.IncomingOwnerIsCaller(EntityModOptions.Replace,
                    entity, ownerAttributePath, _securityContext),
                _ => false
            };
            if (!allowed)
            {
                offenders.Add(DataPermissionRules.OwnerValueRefused(ckTypeId, entity.RtId, ownerAttributePath,
                    ownerKind == RtOwnerAttributeKind.Set));
            }

            return;
        }

        // No declared owner attribute: the owner is the creator, which the import takes from the file.
        if (entity.RtCreatedBy == null && _subjectId != null)
        {
            entity.RtCreatedBy = _subjectId;
        }
        else if (entity.RtCreatedBy == null || entity.RtCreatedBy != _subjectId)
        {
            offenders.Add(DataPermissionRules.OwnerValueRefused(ckTypeId, entity.RtId,
                nameof(RtEntity.RtCreatedBy)));
        }
    }

    /// <summary>
    ///     An association change is a write of its origin. Edges whose origin is an entity of this bulk are decided with
    ///     that entity. Any other origin is checked like the write funnel checks it: Denied refused; under an owned-only
    ///     grant the stored origin must exist, be stored as the origin type and be owned by the caller; a stored origin of
    ///     another type is refused.
    /// </summary>
    private async Task CheckAssociationOriginsAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        IReadOnlyCollection<RtEntity> entities, IReadOnlyCollection<RtAssociation> associations,
        List<OperationMessage> offenders)
    {
        if (associations.Count == 0)
        {
            return;
        }

        var bulkEntityIds = entities.Where(e => e.CkTypeId != null)
            .Select(e => new RtEntityId(e.CkTypeId!, e.RtId)).ToHashSet();
        var foreignOrigins = associations
            .Select(a => new RtEntityId(a.OriginCkTypeId, a.OriginRtId))
            .Where(origin => !bulkEntityIds.Contains(origin))
            .Distinct()
            .GroupBy(origin => origin.CkTypeId);

        foreach (var originGroup in foreignOrigins)
        {
            var ckTypeId = originGroup.Key;
            var access = AccessOf(ckTypeId);
            if (!_rolesKnown)
            {
                WarnRolesUnknown(ckTypeId, access);
            }

            var originIds = originGroup.Select(o => o.RtId).ToList();
            if (access.EnforcedWrite == RtDataAccessLevel.Denied)
            {
                offenders.AddRange(originIds.Select(rtId =>
                    DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, rtId, RtDataAction.Write)));
                continue;
            }

            if (!NeedsStoredRead(ckTypeId, access))
            {
                continue;
            }

            var stored = await ReadStoredAsync(session, runtimeRepository, ckTypeId, originIds).ConfigureAwait(false);
            foreach (var rtId in originIds)
            {
                stored.TryGetValue(rtId, out var storedOrigin);
                if (storedOrigin != null &&
                    !StoredTypeMatch.IsStoredAs(storedOrigin, _ckCacheService, _tenantId, ckTypeId))
                {
                    offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, rtId, RtDataAction.Write));
                    continue;
                }

                var effectiveWrite = access.EnforcedWrite;
                var storedAccess = storedOrigin == null ? null : StoredTypeAccess(storedOrigin, ckTypeId);
                if (storedAccess != null)
                {
                    effectiveWrite = Stricter(effectiveWrite, storedAccess.EnforcedWrite);
                }

                var refused = effectiveWrite switch
                {
                    RtDataAccessLevel.Denied => true,
                    // An edge at an origin that is not stored has no owner: never the caller's (fail closed).
                    RtDataAccessLevel.OwnedOnly => storedOrigin == null ||
                                                   !StoredRecordIsOwnedByCaller(storedOrigin, ckTypeId),
                    _ => false
                };
                if (refused)
                {
                    offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, rtId, RtDataAction.Write));
                }
            }
        }
    }

    /// <summary>
    ///     True when a decision of this type needs the stored records: an owned-only grant (stored owner), a collection
    ///     that also holds types outside the type's subtree (stored as another type), or a derived type whose access is
    ///     stricter than the type's own (a stored derived record is judged by the stricter level). A type alone in its
    ///     collection subtree with no stricter derived type is never read.
    /// </summary>
    private bool NeedsStoredRead(RtCkId<CkTypeId> ckTypeId, DataPermissionRules.TypeAccess access)
    {
        if (access.EnforcedWrite == RtDataAccessLevel.OwnedOnly)
        {
            return true;
        }

        if (!_ckCacheService.TryGetRtCkType(_tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            // Not judgeable without the graph: read, so the stored record decides (fail closed).
            return true;
        }

        return StoredTypeMatch.SharesCollectionWithOtherTypes(typeGraph, _ckCacheService, _tenantId) ||
               HasStricterDerivedType(ckTypeId, typeGraph, access);
    }

    private bool HasStricterDerivedType(RtCkId<CkTypeId> ckTypeId,
        CkTypeGraph typeGraph, DataPermissionRules.TypeAccess access)
    {
        if (_derivedStricterByType.TryGetValue(ckTypeId, out var cached))
        {
            return cached;
        }

        var stricter = typeGraph.GetAllDerivedTypes(false)
            .Select(derived => AccessOf(derived.ToRtCkId()))
            .Any(derivedAccess => derivedAccess.EnforcedWrite > access.EnforcedWrite ||
                                  derivedAccess.AuditWrite > access.AuditWrite);
        _derivedStricterByType[ckTypeId] = stricter;
        return stricter;
    }

    /// <summary>
    ///     Reads the stored records of the given ids raw (within the collection root, whatever their stored type and
    ///     state, as the bulk write replaces by id), in chunks of <see cref="StoredReadChunkSize" />.
    /// </summary>
    private static async Task<Dictionary<OctoObjectId, RtEntity>> ReadStoredAsync(IOctoSession session,
        IRuntimeRepository runtimeRepository, RtCkId<CkTypeId> ckTypeId, IEnumerable<OctoObjectId> rtIds)
    {
        var result = new Dictionary<OctoObjectId, RtEntity>();
        foreach (var chunk in rtIds.Distinct().Chunk(StoredReadChunkSize))
        {
            var stored = await runtimeRepository.GetRawRtEntitiesByRtIdAsync(session, ckTypeId, chunk)
                .ConfigureAwait(false);
            foreach (var entity in stored)
            {
                result[entity.RtId] = entity;
            }
        }

        return result;
    }

    /// <summary>
    ///     The access of the type a matching stored record is stored as, when that is a type other than the imported
    ///     one (a derived type); null when the record carries no type or the imported type itself.
    /// </summary>
    private DataPermissionRules.TypeAccess? StoredTypeAccess(RtEntity storedEntity, RtCkId<CkTypeId> importedTypeId)
    {
        if (storedEntity.CkTypeId == null ||
            storedEntity.CkTypeId.SemanticVersionedFullName == importedTypeId.SemanticVersionedFullName)
        {
            return null;
        }

        return AccessOf(storedEntity.CkTypeId);
    }

    /// <summary>
    ///     True when an existing record the import would overwrite is the caller's under the owned-only grant: it is
    ///     stored as the imported type or one of its derived types (a record of another type sharing the collection is
    ///     never the caller's to overwrite through this type), and its owner, judged with the owner path of its own
    ///     stored type, is the caller.
    /// </summary>
    private bool StoredRecordIsOwnedByCaller(RtEntity storedEntity, RtCkId<CkTypeId> importedTypeId)
    {
        if (!StoredTypeMatch.IsStoredAs(storedEntity, _ckCacheService, _tenantId, importedTypeId))
        {
            return false;
        }

        // A stored record without a type is judged as the imported type. The owner path is resolved through the
        // record's type, so it is judged on a typed copy; the repository's instance stays untouched (a local data
        // source returns the stored object itself).
        var judgedTypeId = storedEntity.CkTypeId ?? importedTypeId;
        var judged = storedEntity.CkTypeId != null
            ? storedEntity
            : new RtEntity(importedTypeId, storedEntity.RtId, storedEntity.Attributes)
            {
                RtCreatedBy = storedEntity.RtCreatedBy
            };
        var storedOwnerAttributePath =
            RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService, _tenantId, judgedTypeId);
        return DataPermissionRules.IsOwnedBy(judged, _ckCacheService, _tenantId, storedOwnerAttributePath,
            _securityContext);
    }

    private static RtDataAccessLevel Stricter(RtDataAccessLevel left, RtDataAccessLevel right) =>
        left >= right ? left : right;

    private void WarnRolesUnknown(RtCkId<CkTypeId> ckTypeId, DataPermissionRules.TypeAccess access)
    {
        var protectedType = access.EnforcedWrite != RtDataAccessLevel.Open ||
                            access.AuditWrite != RtDataAccessLevel.Open;
        if (!protectedType || !_warnedTypes.Add(ckTypeId))
        {
            return;
        }

        _logger.LogWarning(
            "Import into '{TenantId}' by client '{ClientId}' writes '{CkTypeId}', which has data-permission write policies, without the caller's roles: the caller is judged as a caller without roles (fail closed)",
            _tenantId, _loggedClientId, ckTypeId.SemanticVersionedFullName);
    }

    private DataPermissionRules.TypeAccess AccessOf(RtCkId<CkTypeId> ckTypeId)
    {
        if (!_accessByType.TryGetValue(ckTypeId, out var access))
        {
            access = DataPermissionRules.ClassifyType(_ckCacheService, _tenantId, ckTypeId, _policyTable,
                _securityContext);
            _accessByType[ckTypeId] = access;
        }

        return access;
    }
}
