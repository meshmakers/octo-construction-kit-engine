using Meshmakers.Octo.ConstructionKit.Contracts;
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
///     rules (<see cref="DataPermissionRules" />, no second classification) to every bulk before it is written, when the
///     caller context carries the caller's roles (<see cref="RtImportCallerContext.Roles" />):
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
///             a type the caller may write otherwise cannot overwrite a record stored as another type of the same
///             collection root (4973);
///         </item>
///         <item>an AuditOnly policy publishes one write-violation audit event per type and refuses nothing.</item>
///     </list>
///     A refusal throws before the bulk is written; the import transaction is then aborted, so nothing of the file is
///     committed. When the caller context carries no roles (producers that do not pass them yet) nothing is enforced and one
///     warning per protected type names the subject and the type. The instance exists only for a caller import into a
///     tenant with data policies; system imports (blueprint seeds, migrations) and tenants without policies pay nothing.
/// </summary>
internal sealed class ImportDataPolicyEnforcer
{
    private readonly Dictionary<RtCkId<CkTypeId>, DataPermissionRules.TypeAccess> _accessByType = new();
    private readonly IAuditEventSink? _auditEventSink;
    private readonly HashSet<RtCkId<CkTypeId>> _auditedTypes = new();
    private readonly ICkCacheService _ckCacheService;
    private readonly ILogger _logger;
    private readonly RtDataPolicyTable _policyTable;
    private readonly RtSecurityContext _securityContext;
    private readonly string? _subjectId;
    private readonly string _tenantId;
    private readonly bool _rolesKnown;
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
        _rolesKnown = caller.Roles != null;
        _securityContext = RtSecurityContext.ForUser(caller.SubjectId, caller.Roles, caller.PrincipalKind);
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
    ///     Checks one bulk of entities before it is written. Throws an <see cref="ExchangeException" /> that lists every
    ///     offender of the bulk when a write is refused; may stamp <c>RtCreatedBy</c> of new entities of owned-only types
    ///     without a declared owner attribute.
    /// </summary>
    /// <param name="session">The import session (the stored entities are read on it)</param>
    /// <param name="runtimeRepository">The repository of the target tenant</param>
    /// <param name="entities">The entities of the bulk, as they will be written</param>
    internal async Task CheckAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        IReadOnlyCollection<RtEntity> entities)
    {
        var offenders = new List<OperationMessage>();
        foreach (var typeGroup in entities.Where(e => e.CkTypeId != null).GroupBy(e => e.CkTypeId!))
        {
            var access = AccessOf(typeGroup.Key);
            if (!_rolesKnown)
            {
                WarnRolesUnknown(typeGroup.Key, access);
                continue;
            }

            switch (access.EnforcedWrite)
            {
                case RtDataAccessLevel.Denied:
                    offenders.AddRange(typeGroup.Select(entity =>
                        DataPermissionWriteGuard.ForbiddenMessage(typeGroup.Key, entity.RtId, RtDataAction.Write)));
                    break;
                case RtDataAccessLevel.OwnedOnly:
                    await CheckOwnedOnlyAsync(session, runtimeRepository, typeGroup.Key, typeGroup.ToList(), offenders)
                        .ConfigureAwait(false);
                    break;
                default:
                    await CheckStoredAsAnotherTypeAsync(session, runtimeRepository, typeGroup.Key, typeGroup.ToList(),
                        offenders).ConfigureAwait(false);
                    if (access.AuditWrite is RtDataAccessLevel.Denied or RtDataAccessLevel.OwnedOnly &&
                        _auditedTypes.Add(typeGroup.Key))
                    {
                        await DataPermissionRules.PublishWriteAuditAsync(_auditEventSink, _tenantId, _securityContext,
                            typeGroup.Key, RtDataAction.Write).ConfigureAwait(false);
                    }

                    break;
            }
        }

        if (offenders.Count == 0)
        {
            return;
        }

        _logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} write(s) not allowed by the data permissions of the caller (subject '{SubjectId}')",
            _tenantId, offenders.Count, _subjectId);
        throw ExchangeException.DataPolicyWriteDenied(offenders);
    }

    private async Task CheckOwnedOnlyAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyList<RtEntity> entities, List<OperationMessage> offenders)
    {
        var ownerAttributePath =
            RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService, _tenantId, ckTypeId);

        foreach (var entity in entities)
        {
            // The bulk write replaces by id within the collection root, whatever the stored type and also an archived
            // record, so the stored record is read the same way: raw by id on the import session (deliberately not a
            // type- or state-filtered query, and not the caller's read filter).
            var storedEntity = await runtimeRepository
                .GetRtEntityByRtIdAsync(session, new RtEntityId(ckTypeId, entity.RtId)).ConfigureAwait(false);
            if (storedEntity != null && !StoredRecordIsOwnedByCaller(storedEntity, ckTypeId))
            {
                offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write));
                continue;
            }

            if (ownerAttributePath != null)
            {
                // An import writes the whole document (Replace semantics).
                if (!DataPermissionRules.IncomingOwnerIsCaller(EntityModOptions.Replace, entity, ownerAttributePath,
                        _securityContext))
                {
                    offenders.Add(DataPermissionRules.OwnerValueRefused(ckTypeId, entity.RtId, ownerAttributePath));
                }

                continue;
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

        var storedTypeId = storedEntity.CkTypeId ?? importedTypeId;
        var storedOwnerAttributePath =
            RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService, _tenantId, storedTypeId);
        return DataPermissionRules.IsOwnedBy(storedEntity, _ckCacheService, _tenantId, storedOwnerAttributePath,
            _securityContext);
    }

    /// <summary>
    ///     A type the caller may write without an owner restriction still cannot overwrite a record stored as another
    ///     type of the same collection root (the bulk write replaces by id): such an id is refused with 4973. Only types
    ///     whose collection also holds types outside their own subtree are read, one raw read per id.
    /// </summary>
    private async Task CheckStoredAsAnotherTypeAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        RtCkId<CkTypeId> ckTypeId, IReadOnlyList<RtEntity> entities, List<OperationMessage> offenders)
    {
        if (!_ckCacheService.TryGetRtCkType(_tenantId, ckTypeId, out var typeGraph) || typeGraph == null ||
            !StoredTypeMatch.SharesCollectionWithOtherTypes(typeGraph, _ckCacheService, _tenantId))
        {
            return;
        }

        foreach (var entity in entities)
        {
            var storedEntity = await runtimeRepository
                .GetRtEntityByRtIdAsync(session, new RtEntityId(ckTypeId, entity.RtId)).ConfigureAwait(false);
            if (storedEntity != null &&
                !StoredTypeMatch.IsStoredAs(storedEntity, _ckCacheService, _tenantId, ckTypeId))
            {
                offenders.Add(DataPermissionWriteGuard.ForbiddenMessage(ckTypeId, entity.RtId, RtDataAction.Write));
            }
        }
    }

    private void WarnRolesUnknown(RtCkId<CkTypeId> ckTypeId, DataPermissionRules.TypeAccess access)
    {
        var protectedType = access.EnforcedWrite != RtDataAccessLevel.Open ||
                            access.AuditWrite != RtDataAccessLevel.Open;
        if (!protectedType || !_warnedTypes.Add(ckTypeId))
        {
            return;
        }

        _logger.LogWarning(
            "Import into '{TenantId}' by subject '{SubjectId}' writes '{CkTypeId}', which has data-permission write policies, without the caller's roles: the data-permission write rules are not applied",
            _tenantId, _subjectId, ckTypeId.SemanticVersionedFullName);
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
