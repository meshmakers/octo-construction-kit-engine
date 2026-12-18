using System.Diagnostics;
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
/// <param name="Mode">How the violation is treated: Enforce refuses it, AuditOnly reports it</param>
/// <param name="ByTypeWriterSet">
///     True when the violated set is a replacement writer set of the type (<see cref="RtDefaultWritePolicy.RolesByType" />,
///     message 179); false for the broad writer set (message 178)
/// </param>
internal sealed record DefaultWriteViolation(TypeWriteTarget Target, RtCkId<CkTypeId> CkTypeId,
    IReadOnlyList<string> WriterRoles, RtDefaultWriteMode Mode = RtDefaultWriteMode.Enforce,
    bool ByTypeWriterSet = false);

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
///     <para>
///         A type with a <b>replacement writer set</b> (<see cref="RtDefaultWritePolicy.RolesByType" />, by default the
///         deploy-deciding System.Communication types) is written only by a caller that holds a role of every set along
///         its base chain, whatever the broad writer set, the model roles or a data policy grant (an enforced data policy
///         still decides on its own as well). The set is judged in <see cref="RtDefaultWritePolicy.TypeRolesMode" />; a
///         caller that holds no role of the broad writer set either is judged by the stricter of the two modes.
///     </para>
///     <para>
///         What stays as it was: channel writes of <c>writeAccess</c> types (the type write restriction decides them alone),
///         types an enforced data policy targets and without a replacement set (the data-permission write guard decides),
///         system sessions (never judged), and writes of types unknown to the CK cache (the write path reports them).
///     </para>
/// </remarks>
internal static class DefaultWriteGuard
{
    internal const string PathWriteFunnel = "write funnel";
    internal const string PathFilterWrite = "filter write";
    internal const string PathBulkImport = "bulk import";
    internal const string PathRtImport = "rt import";

    /// <summary>True when neither the broad rule nor the replacement writer sets are evaluated.</summary>
    internal static bool IsOff(RtDefaultWritePolicy policy) =>
        policy.Mode == RtDefaultWriteMode.Off && !policy.HasActiveTypeRoles;

    /// <summary>
    ///     True when the rule judges no write in the tenant: it is off, or only its replacement writer sets are active and
    ///     the tenant knows none of their types (an entry covers derived types only through its own type, which a
    ///     tenant with a derived type knows as well).
    /// </summary>
    internal static bool IsOffForTenant(RtDefaultWritePolicy policy, ICkCacheService ckCacheService, string tenantId)
    {
        if (IsOff(policy))
        {
            return true;
        }

        if (policy.Mode != RtDefaultWriteMode.Off)
        {
            return false;
        }

        return !ckCacheService.GetCkTypes(tenantId)
            .Select(typeGraph => typeGraph.CkTypeId.ToRtCkId())
            .Select(rtCkTypeId => (rtCkTypeId.ModelId, rtCkTypeId.ElementId.Name))
            .Any(typeKey => policy.RolesByType.ContainsKey(typeKey) &&
                            policy.TypeRolesModeOf(typeKey) != RtDefaultWriteMode.Off);
    }

    /// <summary>
    ///     Returns the writes the caller may not make under the default writer rule, in the order of the input; empty
    ///     when the rule is off, the caller is a system session or every write is allowed. Each violation carries the mode
    ///     it is treated with.
    /// </summary>
    internal static IReadOnlyList<DefaultWriteViolation> Find(ICkCacheService ckCacheService, string tenantId,
        RtSecurityContext securityContext, RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        IEnumerable<TypeWriteTarget> targets)
    {
        if (IsOff(policy) || securityContext.IsSystem)
        {
            return [];
        }

        var violations = new List<DefaultWriteViolation>();
        var judgementByKey = new Dictionary<(RtCkId<CkTypeId>, bool, RtDataAction), Judgement?>();
        foreach (var target in targets)
        {
            var action = target.Operation == TypeWriteAccessGuard.OperationDelete
                ? RtDataAction.Delete
                : RtDataAction.Write;
            var key = (target.CkTypeId, target.ExactType, action);
            if (!judgementByKey.TryGetValue(key, out var judgement))
            {
                judgement = FindRefusedType(ckCacheService, tenantId, securityContext, policyTable, policy,
                    target.CkTypeId, target.ExactType, action);
                judgementByKey[key] = judgement;
            }

            if (judgement is { } j)
            {
                violations.Add(new DefaultWriteViolation(target, j.CkTypeId, j.WriterRoles, j.Mode, j.ByTypeWriterSet));
            }
        }

        return violations;
    }

    /// <summary>
    ///     Adds one message (178, or 179 for a replacement writer set) per Enforce violation to
    ///     <paramref name="operationResult" />; publishes the AuditOnly ones (one audit event per violated type and
    ///     operation, aggregated by the sink) and lets them pass. Counts every violation in
    ///     <see cref="DataPermissionAudit.DefaultWriteDecisionsMetricName" /> and writes one warning per violated type,
    ///     operation and mode to the service log (<see cref="LogDecisions" />), in Enforce as in AuditOnly.
    /// </summary>
    internal static async Task ReportAsync(IReadOnlyList<DefaultWriteViolation> violations, string tenantId,
        RtSecurityContext securityContext, string path, IAuditEventSink? auditEventSink, ILogger? logger,
        OperationResult operationResult)
    {
        if (violations.Count == 0)
        {
            return;
        }

        CountDecisions(violations, securityContext.PrincipalKind, path);
        LogDecisions(violations, tenantId, securityContext.ClientId, securityContext.PrincipalKind,
            securityContext.Roles, securityContext.WriteChannel, path, logger);
        foreach (var violation in violations.Where(v => v.Mode == RtDefaultWriteMode.Enforce))
        {
            operationResult.AddMessage(ToMessage(violation, securityContext.PrincipalKind, securityContext.Roles));
        }

        var audited = violations.Where(v => v.Mode == RtDefaultWriteMode.AuditOnly).ToList();
        if (audited.Count > 0)
        {
            await PublishAuditAsync(audited, tenantId, securityContext.SubjectId, securityContext.PrincipalKind,
                securityContext.Roles, securityContext.WriteChannel, path, auditEventSink, securityContext.ClientId)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     The client id the service log names for a caller: the token's <c>client_id</c> as the service set it on the
    ///     session (<see cref="RtSecurityContext.ClientId" />), through <see cref="RtLoggableCaller.ClientName" /> (one
    ///     line, an allow-list of characters, at most 128 characters, else <c>none</c>); <c>none</c> when
    ///     it is not known. Never the subject id: a delegated or impersonating token of principal kind Client carries the
    ///     user's <c>sub</c> as its subject.
    /// </summary>
    internal static string LoggableClientId(string? clientId) => RtLoggableCaller.ClientName(clientId);

    /// <summary>
    ///     One structured warning in the service log per violated type, operation and mode of a write call (a batch of
    ///     50 creates of one type is one line), in both modes: Enforce (<c>refused</c>) and AuditOnly (<c>not blocked</c>,
    ///     or <c>change set refused</c> when an Enforce violation of the same call refuses the whole change set). The log
    ///     is how operators see in the cluster's log store which callers and types the rule refuses, or would refuse
    ///     before a cluster switches to Enforce; the audit event lands in the tenant's event repository only. Fields:
    ///     mode, outcome, writer set (<c>default</c> or <c>type</c>), writer roles, operation, type, path, write channel,
    ///     principal kind, the caller's role names, the client id (<see cref="LoggableClientId" />) and the tenant id.
    ///     Never a token, a user's <c>sub</c> or name, an entity id or attribute values.
    /// </summary>
    internal static void LogDecisions(IReadOnlyList<DefaultWriteViolation> violations, string tenantId,
        string? clientId, RtPrincipalKind principalKind, IReadOnlyCollection<string> roles, string? writeChannel,
        string path, ILogger? logger)
    {
        if (logger == null || violations.Count == 0)
        {
            return;
        }

        var loggedClientId = LoggableClientId(clientId);
        var changeSetRefused = violations.Any(v => v.Mode == RtDefaultWriteMode.Enforce);
        // Role names and the channel are caller-derived too: the same allow-list as the client id.
        var callerRoles = RtLoggableCaller.Roles(roles);
        var loggedChannel = RtLoggableCaller.Name(writeChannel);
        foreach (var violation in violations.DistinctBy(v => (v.CkTypeId, v.Target.Operation, v.Mode)))
        {
            var outcome = violation.Mode == RtDefaultWriteMode.Enforce ? "refused"
                : changeSetRefused ? "change set refused"
                : "not blocked";
            logger.LogWarning(
                "Default writer rule ({Mode}, {Outcome}): client '{ClientId}' ({PrincipalKind}, roles: {Roles}) operation '{Operation}' on '{CkTypeId}' in tenant '{TenantId}' through the {Path} (channel {WriteChannel}) without a role of [{WriterRoles}] ({WriterSet} writer set)",
                violation.Mode, outcome, loggedClientId, principalKind, callerRoles,
                violation.Target.Operation, violation.CkTypeId.SemanticVersionedFullName, tenantId, path,
                loggedChannel,
                violation.WriterRoles.Count == 0 ? "none" : string.Join(", ", violation.WriterRoles),
                violation.ByTypeWriterSet ? "type" : "default");
        }
    }

    /// <summary>
    ///     Counts each violation once in <see cref="DataPermissionAudit.DefaultWriteDecisions" /> (outcome
    ///     <c>denied</c> or <c>would_deny</c>, writer set <c>default</c> or <c>type</c>, operation, path, principal kind;
    ///     never tenant, subject, type or values).
    /// </summary>
    internal static void CountDecisions(IEnumerable<DefaultWriteViolation> violations, RtPrincipalKind principalKind,
        string path)
    {
        foreach (var violation in violations)
        {
            DataPermissionAudit.DefaultWriteDecisions.Add(1, new TagList
            {
                { "outcome", violation.Mode == RtDefaultWriteMode.Enforce ? "denied" : "would_deny" },
                { "writer_set", violation.ByTypeWriterSet ? "type" : "default" },
                { "operation", violation.Target.Operation },
                { "path", path },
                { "principal_kind", principalKind.ToString() }
            });
        }
    }

    /// <summary>
    ///     The AuditOnly report: one audit event per violated type and operation (the event carries the subject for the
    ///     tenant's own audit trail; its log form <see cref="AuditEvent.LogMessage" /> names <paramref name="clientId" />
    ///     instead, AB#10636). The service log line comes from <see cref="LogDecisions" />, which callers run for every
    ///     violation whatever its mode.
    /// </summary>
    internal static async Task PublishAuditAsync(IReadOnlyList<DefaultWriteViolation> violations, string tenantId,
        string? subjectId, RtPrincipalKind principalKind, IReadOnlyCollection<string> roles, string? writeChannel,
        string path, IAuditEventSink? auditEventSink, string? clientId)
    {
        foreach (var violation in violations.DistinctBy(v => (v.CkTypeId, v.Target.Operation)))
        {
            await DataPermissionAudit.PublishDefaultWriteViolationAsync(auditEventSink, tenantId, subjectId,
                principalKind.ToString(), roles, violation.CkTypeId.SemanticVersionedFullName,
                violation.Target.Operation, path, writeChannel, clientId).ConfigureAwait(false);
        }
    }

    internal static OperationMessage ToMessage(DefaultWriteViolation violation, RtPrincipalKind principalKind,
        IReadOnlyCollection<string> roles)
    {
        var ckTypeId = violation.CkTypeId.SemanticVersionedFullName;
        var rtId = violation.Target.RtId?.ToString() ?? "new";
        var writerRoles = violation.WriterRoles.Count == 0 ? "none" : string.Join(", ", violation.WriterRoles);
        var callerRoles = roles.Count == 0 ? "none" : string.Join(", ", roles.OrderBy(r => r, StringComparer.Ordinal));
        return violation.ByTypeWriterSet
            ? MessageCodes.RtTypeWriterRoleDenied($"{ckTypeId}@{violation.Target.RtId}", violation.Target.Operation,
                rtId, ckTypeId, writerRoles, principalKind, callerRoles)
            : MessageCodes.RtDefaultWriteDenied($"{ckTypeId}@{violation.Target.RtId}", violation.Target.Operation,
                rtId, ckTypeId, writerRoles, principalKind, callerRoles);
    }

    /// <summary>
    ///     The strictest violation of the write: the target's type, and when the target is not exact also every derived
    ///     type (a write naming a base type may hit a stored entity of a derived type). Every type is judged, because the
    ///     modes can differ per type: an AuditOnly violation of the named base type must not hide an Enforce violation of
    ///     a derived type (Enforce wins, then the first AuditOnly).
    /// </summary>
    private static Judgement? FindRefusedType(ICkCacheService ckCacheService, string tenantId,
        RtSecurityContext securityContext, RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        RtCkId<CkTypeId> ckTypeId, bool exactType, RtDataAction action)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            return null;
        }

        IEnumerable<RtCkId<CkTypeId>> candidates = exactType
            ? [ckTypeId]
            : new[] { ckTypeId }.Concat(typeGraph.GetAllDerivedTypes(false).Select(d => d.ToRtCkId()));
        Judgement? strictest = null;
        foreach (var candidate in candidates)
        {
            if (Judge(ckCacheService, tenantId, securityContext, policyTable, policy, candidate, action) is not
                { } judgement)
            {
                continue;
            }

            if (judgement.Mode == RtDefaultWriteMode.Enforce)
            {
                return judgement;
            }

            strictest ??= judgement;
        }

        return strictest;
    }

    /// <summary>The violation of one type, or null when the caller may write it.</summary>
    private static Judgement? Judge(ICkCacheService ckCacheService, string tenantId,
        RtSecurityContext securityContext, RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        RtCkId<CkTypeId> ckTypeId, RtDataAction action)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var typeGraph) || typeGraph == null)
        {
            return null;
        }

        if (AdmittedThroughChannel(ckCacheService, tenantId, typeGraph, securityContext.WriteChannel))
        {
            // A trusted in-process channel that every writeAccess block along the chain lists: no role needed.
            return null;
        }

        var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(ckCacheService, tenantId, ckTypeId);
        var broadAllowed = policy.Mode == RtDefaultWriteMode.Off ||
                           IsAllowedByBroadRule(policyTable, policy, securityContext, selfAndBase, action);

        var replacements = policy.ActiveReplacementsOf(SelfAndBaseKeys(ckCacheService, tenantId, ckTypeId));
        if (replacements.Count > 0)
        {
            // A role of every set along the chain: an entry of a derived type only narrows its base type's set. Each
            // entry the caller fails is judged in its own mode (an entry a host raised to Enforce stays Enforce).
            var failed = replacements.Where(r => !securityContext.Roles.Any(r.Roles.Contains)).ToList();
            if (failed.Count == 0)
            {
                // A replacement set admits on its own only while all its entries are enforced; an entry still in its
                // AuditOnly stage does not widen what the broad set allows (a role only the entry lists, not the broad
                // set, would otherwise pass a broad Enforce).
                if (broadAllowed || replacements.All(r => r.Mode == RtDefaultWriteMode.Enforce))
                {
                    return null;
                }

                return new Judgement(ckTypeId, policy.WriterRolesOf(ModelIdsOf(selfAndBase)), policy.Mode, false);
            }

            var mode = failed.Aggregate(broadAllowed ? RtDefaultWriteMode.Off : policy.Mode,
                (current, entry) => Stricter(current, entry.Mode));
            return new Judgement(ckTypeId, Intersection(replacements.Select(r => r.Roles).ToList()), mode, true);
        }

        return broadAllowed
            ? null
            : new Judgement(ckTypeId, policy.WriterRolesOf(ModelIdsOf(selfAndBase)), policy.Mode, false);
    }

    private static bool IsAllowedByBroadRule(RtDataPolicyTable policyTable, RtDefaultWritePolicy policy,
        RtSecurityContext securityContext, IReadOnlyList<string> selfAndBase, RtDataAction action)
    {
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

    private static RtDefaultWriteMode Stricter(RtDefaultWriteMode a, RtDefaultWriteMode b) =>
        a == RtDefaultWriteMode.Enforce || b == RtDefaultWriteMode.Enforce ? RtDefaultWriteMode.Enforce
        : a == RtDefaultWriteMode.AuditOnly || b == RtDefaultWriteMode.AuditOnly ? RtDefaultWriteMode.AuditOnly
        : RtDefaultWriteMode.Off;

    private static IReadOnlyList<string> Intersection(IReadOnlyList<IReadOnlySet<string>> sets)
    {
        var roles = new SortedSet<string>(sets[0], StringComparer.Ordinal);
        foreach (var set in sets.Skip(1))
        {
            roles.IntersectWith(set);
        }

        return roles.ToList();
    }

    /// <summary>(model id, type name) without versions of a type and its base types, the type first.</summary>
    private static IEnumerable<(string ModelId, string TypeName)> SelfAndBaseKeys(ICkCacheService ckCacheService,
        string tenantId, RtCkId<CkTypeId> ckTypeId)
    {
        yield return (ckTypeId.ModelId, ckTypeId.ElementId.Name);
        if (!ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var graph) || graph == null)
        {
            yield break;
        }

        var baseCkTypeId = graph.DerivedFromCkTypeId;
        while (baseCkTypeId != null)
        {
            var baseRtCkId = baseCkTypeId.ToRtCkId();
            yield return (baseRtCkId.ModelId, baseRtCkId.ElementId.Name);
            if (!ckCacheService.TryGetCkType(tenantId, baseCkTypeId, out var baseGraph) || baseGraph == null)
            {
                yield break;
            }

            baseCkTypeId = baseGraph.DerivedFromCkTypeId;
        }
    }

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

    private sealed record Judgement(RtCkId<CkTypeId> CkTypeId, IReadOnlyList<string> WriterRoles,
        RtDefaultWriteMode Mode, bool ByTypeWriterSet);
}
