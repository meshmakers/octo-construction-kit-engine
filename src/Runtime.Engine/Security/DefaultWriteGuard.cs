using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.Security;

/// <summary>One write the default writer rule refuses (Enforce) or reports (AuditOnly).</summary>
/// <param name="Target">The write as the caller addressed it</param>
/// <param name="CkTypeId">The type whose writer set the caller lacks (the target's type or one of its derived types)</param>
/// <param name="WriterRoles">The writer set of that type</param>
internal sealed record DefaultWriteViolation(TypeWriteTarget Target, RtCkId<CkTypeId> CkTypeId,
    IReadOnlyList<string> WriterRoles);

/// <summary>
///     The default writer rule (<see cref="RtDefaultWritePolicy" />): a non-system caller writes an entity of a type that
///     no enforced data policy governs only when it holds a role of the type's writer set, or a role an AuditOnly data
///     policy grants for that action on the type. A type with <c>writeAccess</c> is judged as well when the caller is
///     admitted by its principal kind (a kind is not a role); a caller on a write channel that every block lists writes
///     without a role. Without it every authenticated principal could
///     write every such type (default open). A pure read of the CK cache and the policy table: callers run it before the
///     first write; a refusal in Enforce rejects the whole change set.
/// </summary>
/// <remarks>
///     What stays as it was: channel writes of <c>writeAccess</c> types (the type write restriction decides them alone),
///     types an enforced data policy targets (the data-permission write guard decides),
///     system sessions (never judged), and writes of types unknown to the CK cache (the write path reports them).
/// </remarks>
internal static class DefaultWriteGuard
{
    internal const string PathWriteFunnel = "write funnel";
    internal const string PathFilterWrite = "filter write";
    internal const string PathBulkImport = "bulk import";
    internal const string PathRtImport = "rt import";

    /// <summary>
    ///     Returns the writes the caller may not make under the default writer rule, in the order of the input; empty
    ///     when the rule is off, the caller is a system session or every write is allowed.
    /// </summary>
    internal static IReadOnlyList<DefaultWriteViolation> Find(ICkCacheService ckCacheService, string tenantId,
        RtSecurityContext securityContext, RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        IEnumerable<TypeWriteTarget> targets)
    {
        if (policy.Mode == RtDefaultWriteMode.Off || securityContext.IsSystem)
        {
            return [];
        }

        var violations = new List<DefaultWriteViolation>();
        var refusedTypeByKey = new Dictionary<(RtCkId<CkTypeId>, bool, RtDataAction), RtCkId<CkTypeId>?>();
        foreach (var target in targets)
        {
            var action = target.Operation == TypeWriteAccessGuard.OperationDelete
                ? RtDataAction.Delete
                : RtDataAction.Write;
            var key = (target.CkTypeId, target.ExactType, action);
            if (!refusedTypeByKey.TryGetValue(key, out var refusedType))
            {
                refusedType = FindRefusedType(ckCacheService, tenantId, securityContext, policyTable, policy,
                    target.CkTypeId, target.ExactType, action);
                refusedTypeByKey[key] = refusedType;
            }

            if (refusedType is { } t)
            {
                violations.Add(new DefaultWriteViolation(target, t,
                    policy.WriterRolesOf(ModelIdsOf(ckCacheService, tenantId, t))));
            }
        }

        return violations;
    }

    /// <summary>
    ///     Enforce: adds one message 178 per violation to <paramref name="operationResult" />. AuditOnly: publishes one
    ///     audit event per violated type and operation (aggregated by the sink) and lets the writes pass; without a sink
    ///     it logs a warning instead.
    /// </summary>
    internal static async Task ReportAsync(IReadOnlyList<DefaultWriteViolation> violations, RtDefaultWriteMode mode,
        string tenantId, RtSecurityContext securityContext, string path, IAuditEventSink? auditEventSink,
        ILogger? logger, OperationResult operationResult)
    {
        if (violations.Count == 0)
        {
            return;
        }

        if (mode == RtDefaultWriteMode.Enforce)
        {
            foreach (var violation in violations)
            {
                operationResult.AddMessage(ToMessage(violation, securityContext.PrincipalKind, securityContext.Roles));
            }

            return;
        }

        await PublishAuditAsync(violations, tenantId, securityContext.SubjectId, securityContext.PrincipalKind,
            securityContext.Roles, securityContext.WriteChannel, path, auditEventSink, logger).ConfigureAwait(false);
    }

    /// <summary>
    ///     The AuditOnly report: one audit event per violated type and operation, and always one structured warning in
    ///     the service log. The log is the cluster-wide survey before Enforce: the audit event lands in the tenant's event
    ///     repository only (and is lost where the tenant cannot store it, e.g. without the System.Notification event type).
    /// </summary>
    internal static async Task PublishAuditAsync(IReadOnlyList<DefaultWriteViolation> violations, string tenantId,
        string? subjectId, RtPrincipalKind principalKind, IReadOnlyCollection<string> roles, string? writeChannel,
        string path, IAuditEventSink? auditEventSink, ILogger? logger)
    {
        foreach (var violation in violations.DistinctBy(v => (v.CkTypeId, v.Target.Operation)))
        {
            var ckTypeId = violation.CkTypeId.SemanticVersionedFullName;
            await DataPermissionAudit.PublishDefaultWriteViolationAsync(auditEventSink, tenantId, subjectId,
                principalKind.ToString(), roles, ckTypeId, violation.Target.Operation, path, writeChannel)
                .ConfigureAwait(false);
            logger?.LogWarning(
                "Default writer rule (AuditOnly, not blocked): subject '{SubjectId}' ({PrincipalKind}, roles: {Roles}) performed '{Operation}' on '{CkTypeId}' in tenant '{TenantId}' through the {Path} (channel {WriteChannel}) without a role of [{WriterRoles}]",
                subjectId ?? "<unknown>", principalKind, roles.Count == 0 ? "none" : string.Join(", ", roles),
                violation.Target.Operation, ckTypeId, tenantId, path, writeChannel ?? "none",
                string.Join(", ", violation.WriterRoles));
        }
    }

    internal static OperationMessage ToMessage(DefaultWriteViolation violation, RtPrincipalKind principalKind,
        IReadOnlyCollection<string> roles)
    {
        var ckTypeId = violation.CkTypeId.SemanticVersionedFullName;
        var rtId = violation.Target.RtId?.ToString() ?? "new";
        return MessageCodes.RtDefaultWriteDenied($"{ckTypeId}@{violation.Target.RtId}", violation.Target.Operation,
            rtId, ckTypeId, string.Join(", ", violation.WriterRoles), principalKind,
            roles.Count == 0 ? "none" : string.Join(", ", roles.OrderBy(r => r, StringComparer.Ordinal)));
    }

    /// <summary>
    ///     The first type of the write that the caller may not write: the target's type, and when the target is not
    ///     exact also each derived type (a write naming a base type may hit a stored entity of a derived type).
    /// </summary>
    private static RtCkId<CkTypeId>? FindRefusedType(ICkCacheService ckCacheService, string tenantId,
        RtSecurityContext securityContext, RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        RtCkId<CkTypeId> ckTypeId, bool exactType, RtDataAction action)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            return null;
        }

        if (!IsAllowed(ckCacheService, tenantId, securityContext, policyTable, policy, ckTypeId, action))
        {
            return ckTypeId;
        }

        if (exactType)
        {
            return null;
        }

        foreach (var derivedTypeId in typeGraph.GetAllDerivedTypes(false))
        {
            var derivedRtCkId = derivedTypeId.ToRtCkId();
            if (!IsAllowed(ckCacheService, tenantId, securityContext, policyTable, policy, derivedRtCkId, action))
            {
                return derivedRtCkId;
            }
        }

        return null;
    }

    private static bool IsAllowed(ICkCacheService ckCacheService, string tenantId, RtSecurityContext securityContext,
        RtDataPolicyTable policyTable, RtDefaultWritePolicy policy, RtCkId<CkTypeId> ckTypeId, RtDataAction action)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            return true;
        }

        if (AdmittedThroughChannel(ckCacheService, tenantId, typeGraph, securityContext.WriteChannel))
        {
            // A trusted in-process channel that every writeAccess block along the chain lists: no role needed.
            return true;
        }

        var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(ckCacheService, tenantId, ckTypeId);
        if (RtDataAccessEvaluator.Classify(policyTable, selfAndBase, action, securityContext, false) !=
            RtDataAccessLevel.Open)
        {
            // An enforced data policy governs the type: the data-permission write guard decides.
            return true;
        }

        var auditView = RtDataAccessEvaluator.Classify(policyTable, selfAndBase, action, securityContext, true);
        if (auditView is RtDataAccessLevel.Allowed or RtDataAccessLevel.OwnedOnly)
        {
            // An AuditOnly data policy grants the caller this action on the type.
            return true;
        }

        return policy.Admits(ModelIdsOf(selfAndBase), securityContext.Roles);
    }

    /// <summary>The CK model ids (without version) of a type and its base types.</summary>
    private static IEnumerable<string> ModelIdsOf(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> ckTypeId) =>
        ModelIdsOf(RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(ckCacheService, tenantId, ckTypeId));

    private static IEnumerable<string> ModelIdsOf(IEnumerable<string> selfAndBaseFullNames) =>
        selfAndBaseFullNames.Select(n => n.Split('/', 2)[0]).Distinct(StringComparer.Ordinal);

    /// <summary>
    ///     True when the type declares <c>writeAccess</c> (own or inherited) and every block along the inheritance chain
    ///     lists <paramref name="writeChannel" />. An admission through a principal kind alone (for example
    ///     <c>principals: [Interactive, Client]</c>) is not enough: the caller needs a role of the writer set as well.
    /// </summary>
    private static bool AdmittedThroughChannel(ICkCacheService ckCacheService, string tenantId,
        ConstructionKit.Contracts.DependencyGraph.CkTypeGraph typeGraph, string? writeChannel)
    {
        if (writeChannel == null)
        {
            return false;
        }

        var blocks = new List<ConstructionKit.Contracts.DataTransferObjects.CkTypeWriteAccessDto>();
        if (typeGraph.WriteAccess != null)
        {
            blocks.Add(typeGraph.WriteAccess);
        }

        foreach (var inheritance in typeGraph.BaseTypes)
        {
            if (ckCacheService.TryGetCkType(tenantId, inheritance.BaseCkTypeId, out var baseGraph) &&
                baseGraph?.WriteAccess != null)
            {
                blocks.Add(baseGraph.WriteAccess);
            }
        }

        return blocks.Count > 0 &&
               blocks.All(b => (b.Channels ?? []).Contains(writeChannel, StringComparer.Ordinal));
    }
}
