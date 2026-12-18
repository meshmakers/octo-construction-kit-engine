using System.Collections.Concurrent;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.Security;

/// <summary>
///     Builds the caller-specific, tenant-global read filter from the resolved policy table (AB#4973) and the default
///     reader rule (<see cref="RtDefaultReadPolicy" />, AB#10501).
/// </summary>
internal class DataSecurityFilterFactory : IDataSecurityFilterFactory
{
    private static readonly TimeSpan ScopeCacheTtl = TimeSpan.FromSeconds(60);
    private const int MaxScopeCacheEntries = 1000;

    private readonly IDataPermissionResolver _dataPermissionResolver;
    private readonly ICkCacheService _ckCacheService;
    private readonly RtDefaultReadPolicy _configuredReadPolicy;
    private readonly ConcurrentDictionary<string, ScopeCacheEntry> _scopeCache = new(StringComparer.Ordinal);

    public DataSecurityFilterFactory(IDataPermissionResolver dataPermissionResolver, ICkCacheService ckCacheService,
        IOptions<RtDefaultReadOptions>? defaultReadOptions = null,
        ILogger<DataSecurityFilterFactory>? logger = null)
    {
        _dataPermissionResolver = dataPermissionResolver;
        _ckCacheService = ckCacheService;
        _configuredReadPolicy = defaultReadOptions?.Value.ToPolicy() ?? RtDefaultReadPolicy.Default;
        if (_configuredReadPolicy.UndefinedModeSettings.Count > 0)
        {
            (logger ?? (ILogger)NullLogger.Instance).LogWarning(
                "Default reader rule: undefined mode in {SectionName} setting(s) {Settings}; taken as Enforce (fail closed)",
                RtDefaultReadOptions.SectionName, string.Join(", ", _configuredReadPolicy.UndefinedModeSettings));
        }
    }

    /// <summary>The default reader rule this factory applies: the resolver's, else the host's configured one.</summary>
    internal RtDefaultReadPolicy ReadPolicy => _dataPermissionResolver.DefaultReadPolicy ?? _configuredReadPolicy;

    /// <inheritdoc />
    public async Task<RtDataSecurityQueryFilter?> CreateAsync(IRuntimeRepository runtimeRepository,
        RtSecurityContext securityContext)
    {
        if (securityContext.IsSystem)
        {
            return null;
        }

        var table = await _dataPermissionResolver.GetPolicyTableAsync(runtimeRepository).ConfigureAwait(false);
        var readPolicy = ReadPolicy;
        if (!table.HasRules && readPolicy.Mode == RtDefaultReadMode.Off)
        {
            return null;
        }

        var tenantId = runtimeRepository.TenantId;

        // Expand every rule target to its concrete derived types once.
        var enforcedConcrete = new HashSet<string>(StringComparer.Ordinal);
        var auditConcrete = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in table.Rules)
        {
            var bucket = rule.AuditOnly ? auditConcrete : enforcedConcrete;
            foreach (var target in rule.TargetCkTypeIds)
            {
                foreach (var concrete in ExpandToConcreteTypeIds(tenantId, target))
                {
                    bucket.Add(concrete);
                }
            }
        }

        var allowed = new HashSet<string>(StringComparer.Ordinal);
        var ownedOnly = new HashSet<string>(StringComparer.Ordinal);
        foreach (var concrete in enforcedConcrete)
        {
            var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(_ckCacheService, tenantId,
                new RtCkId<CkTypeId>(concrete));
            var level = RtDataAccessEvaluator.Classify(table, selfAndBase, RtDataAction.Read, securityContext,
                includeAuditOnlyPolicies: false);
            switch (level)
            {
                case RtDataAccessLevel.Allowed:
                    allowed.Add(concrete);
                    break;
                case RtDataAccessLevel.OwnedOnly:
                    ownedOnly.Add(concrete);
                    break;
            }
        }

        // Types where only audit policies would restrict the caller: access stays open, reads get logged.
        var auditDenied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var concrete in auditConcrete)
        {
            if (enforcedConcrete.Contains(concrete))
            {
                continue;
            }

            var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(_ckCacheService, tenantId,
                new RtCkId<CkTypeId>(concrete));
            var auditLevel = RtDataAccessEvaluator.Classify(table, selfAndBase, RtDataAction.Read, securityContext,
                includeAuditOnlyPolicies: true);
            if (auditLevel is RtDataAccessLevel.Denied or RtDataAccessLevel.OwnedOnly)
            {
                auditDenied.Add(concrete);
            }
        }

        // AB#10501: the default reader rule judges every type no enforced policy governs.
        var protectedTypes = enforcedConcrete;
        var defaultDeny = false;
        RtDefaultReadScope? defaultReadAudit = null;
        var scope = readPolicy.Mode == RtDefaultReadMode.Off
            ? null
            : GetReadScope(tenantId, table, readPolicy, securityContext, enforcedConcrete);
        if (scope is { IsEmpty: false })
        {
            if (readPolicy.Mode == RtDefaultReadMode.Enforce)
            {
                if (scope.AllExceptReadable)
                {
                    defaultDeny = true;
                    allowed.UnionWith(scope.ReadableCkTypeIds);
                }
                else
                {
                    protectedTypes = new HashSet<string>(enforcedConcrete, StringComparer.Ordinal);
                    protectedTypes.UnionWith(scope.DeniedCkTypeIds);
                }
            }
            else
            {
                defaultReadAudit = scope;
            }
        }

        if (protectedTypes.Count == 0 && auditDenied.Count == 0 && !defaultDeny && defaultReadAudit == null)
        {
            return null;
        }

        // AB#4978: owned-only types whose CK type declares (or inherits) an owner attribute compare
        // that attribute's value against the subject instead of the stamped rtCreatedBy.
        Dictionary<string, string>? ownerAttributes = null;
        foreach (var concrete in ownedOnly)
        {
            var ownerAttributePath = RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath(_ckCacheService,
                tenantId, new RtCkId<CkTypeId>(concrete));
            if (ownerAttributePath != null)
            {
                (ownerAttributes ??= new Dictionary<string, string>(StringComparer.Ordinal))[concrete] =
                    ownerAttributePath;
            }
        }

        return new RtDataSecurityQueryFilter(protectedTypes, allowed, ownedOnly, securityContext.SubjectId,
            auditDenied, ownerAttributes, defaultDeny, defaultReadAudit);
    }

    /// <summary>
    ///     What the default reader rule denies the caller, or null when it denies nothing. Cached per tenant, policy
    ///     table, rule, role set and whether a subject is set for <see cref="ScopeCacheTtl" />: the scope does not
    ///     depend on which subject it is, but an owned-only grant admits only a caller with a subject.
    /// </summary>
    private RtDefaultReadScope? GetReadScope(string tenantId, RtDataPolicyTable table, RtDefaultReadPolicy policy,
        RtSecurityContext securityContext, IReadOnlySet<string> enforcedConcrete)
    {
        var roles = securityContext.Roles.OrderBy(r => r, StringComparer.Ordinal).ToList();
        var subjectMarker = securityContext.SubjectId is null ? "s0" : "s1";
        var key = tenantId + "\n" + subjectMarker + "\n" + string.Join("\n", roles);
        var now = DateTime.UtcNow;
        if (_scopeCache.TryGetValue(key, out var cached) && cached.ExpiresAtUtc > now &&
            ReferenceEquals(cached.Table, table) && ReferenceEquals(cached.Policy, policy))
        {
            return cached.Scope;
        }

        var scope = ComputeReadScope(tenantId, table, policy, securityContext, enforcedConcrete);
        if (_scopeCache.Count >= MaxScopeCacheEntries)
        {
            _scopeCache.Clear();
        }

        _scopeCache[key] = new ScopeCacheEntry(table, policy, scope, now.Add(ScopeCacheTtl));
        return scope;
    }

    private RtDefaultReadScope? ComputeReadScope(string tenantId, RtDataPolicyTable table,
        RtDefaultReadPolicy policy, RtSecurityContext securityContext, IReadOnlySet<string> enforcedConcrete)
    {
        var broad = policy.AdmitsBroadly(securityContext.Roles);
        if (broad && policy.ReplacementRolesByModel.Count == 0)
        {
            // In the broad reader set and no replacement set: every open type is readable.
            return null;
        }

        var readable = new HashSet<string>(StringComparer.Ordinal);
        var denied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in _ckCacheService.GetCkTypes(tenantId))
        {
            var rtCkTypeId = type.CkTypeId.ToRtCkId();
            var name = rtCkTypeId.SemanticVersionedFullName;
            if (enforcedConcrete.Contains(name))
            {
                // An enforced data policy governs the type and decides alone.
                continue;
            }

            var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(_ckCacheService, tenantId,
                rtCkTypeId);
            if (IsAdmitted(table, policy, securityContext, selfAndBase))
            {
                readable.Add(name);
            }
            else
            {
                denied.Add(name);
            }
        }

        var enforced = new HashSet<string>(enforcedConcrete, StringComparer.Ordinal);
        if (broad)
        {
            return denied.Count == 0 ? null : new RtDefaultReadScope(false, new HashSet<string>(), denied, enforced);
        }

        return new RtDefaultReadScope(true, readable, new HashSet<string>(), enforced);
    }

    /// <summary>
    ///     True when the caller may read an open type: a role of every replacement set along the chain (an AuditOnly
    ///     grant does not widen it); otherwise a role of the broad set or the model roles, a role of the per-type entry
    ///     of exactly this type (AB#11295), or a role an AuditOnly policy grants Read on the type.
    /// </summary>
    private static bool IsAdmitted(RtDataPolicyTable table, RtDefaultReadPolicy policy,
        RtSecurityContext securityContext, IReadOnlyList<string> selfAndBase)
    {
        var models = selfAndBase.Select(n => n.Split('/', 2)[0]).Distinct(StringComparer.Ordinal).ToList();
        if (policy.ReplacementSetsOf(models).Count > 0)
        {
            return policy.Admits(models, securityContext.Roles);
        }

        if (policy.Admits(models, securityContext.Roles))
        {
            return true;
        }

        // AB#11295: a per-type entry admits exactly the stored type (selfAndBase[0]), never a type derived from it.
        if (policy.AdmitsType(selfAndBase[0], securityContext.Roles))
        {
            return true;
        }

        if (!table.HasRules)
        {
            return false;
        }

        var auditView = RtDataAccessEvaluator.Classify(table, selfAndBase, RtDataAction.Read, securityContext, true);
        return auditView is RtDataAccessLevel.Allowed or RtDataAccessLevel.OwnedOnly;
    }

    private IReadOnlyCollection<string> ExpandToConcreteTypeIds(string tenantId, string targetCkTypeId)
    {
        var rtCkTypeId = new RtCkId<CkTypeId>(targetCkTypeId);
        if (!_ckCacheService.TryGetRtCkType(tenantId, rtCkTypeId, out var graph) || graph == null)
        {
            // Unknown target (e.g. model not installed): keep the literal id so the predicate still
            // matches rows of that type verbatim — fail closed rather than silently open.
            return [targetCkTypeId];
        }

        return new HashSet<string>(graph.GetAllDerivedTypes(true).Select(t => t.ToRtCkId().SemanticVersionedFullName),
            StringComparer.Ordinal);
    }

    private sealed record ScopeCacheEntry(
        RtDataPolicyTable Table,
        RtDefaultReadPolicy Policy,
        RtDefaultReadScope? Scope,
        DateTime ExpiresAtUtc);
}
