using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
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
///             under an owned-only Write grant, a stored entity the import would overwrite (Upsert) must be owned by the
///             caller (4973), and the owner value the import writes must be the caller (10106): the declared owner
///             attribute (after the caller-path preserve pass, so an omitted owner keeps the stored one), or for a type
///             without one a foreign <c>RtCreatedBy</c> (a missing one is stamped with the caller, as the funnel stamps
///             an insert);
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
                case RtDataAccessLevel.Open or RtDataAccessLevel.Allowed when
                    access.AuditWrite is RtDataAccessLevel.Denied or RtDataAccessLevel.OwnedOnly:
                    if (_auditedTypes.Add(typeGroup.Key))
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

        // Raw read on the import session (deliberately not a caller-filtered query): the stored owner decides.
        var ids = entities.Select(e => e.RtId).Distinct().ToList();
        var result = await runtimeRepository.GetRtEntitiesByIdAsync(session, ckTypeId, ids,
            RtEntityQueryOptions.Create(), take: ids.Count).ConfigureAwait(false);
        var stored = result.Items.ToDictionary(e => e.RtId);

        foreach (var entity in entities)
        {
            if (stored.TryGetValue(entity.RtId, out var storedEntity) &&
                !DataPermissionRules.IsOwnedBy(storedEntity, _ckCacheService, _tenantId, ownerAttributePath,
                    _securityContext))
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
