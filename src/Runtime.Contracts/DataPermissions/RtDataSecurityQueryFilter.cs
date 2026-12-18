using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;

namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     A caller-specific, tenant-global read filter derived from the policy table (AB#4973) and the default reader rule
///     (<see cref="RtDefaultReadPolicy" />, AB#10501). All type ids are runtime full names ("Model/Type"), expanded to
///     concrete derived types, so the filter applies uniformly to any entity row by its stored type id: root queries,
///     association stages and navigation lookups. A row passes when its type is unprotected, allowed, or owned-only and
///     owned by the caller; with <paramref name="DefaultDeny" /> every type counts as protected.
/// </summary>
/// <param name="ProtectedCkTypeIds">
///     All concrete type ids any enforcing policy protects, plus the types the default reader rule (Enforce) denies a
///     caller that holds a role of the broad reader set
/// </param>
/// <param name="AllowedCkTypeIds">
///     Protected types the caller may fully read; with <paramref name="DefaultDeny" /> also every open type the caller's
///     roles admit under the default reader rule
/// </param>
/// <param name="OwnedOnlyCkTypeIds">Protected types the caller may read own entities of</param>
/// <param name="SubjectId">Subject id for the owned-only predicate</param>
/// <param name="AuditDeniedCkTypeIds">
///     Types where only AuditOnly policies would restrict the caller — access stays open, but reads
///     should be logged as would-be violations
/// </param>
/// <param name="OwnedOnlyOwnerAttributes">
///     Per owned-only type the CK-model-declared owner attribute path (AB#4978). Types without an
///     entry use the default ownership predicate (server-stamped rtCreatedBy); types with an entry
///     compare the value at the String- or StringArray-terminated path (Record segments allowed) against
///     <paramref name="SubjectId" />; a StringArray (owner set) matches when any element is the subject.
/// </param>
/// <param name="DefaultDeny">
///     The default reader rule is enforced for a caller outside the broad reader set (AB#10501): a row passes only
///     when its stored type is in <paramref name="AllowedCkTypeIds" />, or owned-only and owned by the caller. A row of
///     a type unknown to the CK cache is denied (fail closed).
/// </param>
/// <param name="DefaultReadAudit">
///     The default reader rule in AuditOnly: which queried types it would deny the caller. Access stays open; reads of
///     those types are logged and published as would-deny reads.
/// </param>
public sealed record RtDataSecurityQueryFilter(
    IReadOnlyCollection<string> ProtectedCkTypeIds,
    IReadOnlyCollection<string> AllowedCkTypeIds,
    IReadOnlyCollection<string> OwnedOnlyCkTypeIds,
    string? SubjectId,
    IReadOnlyCollection<string> AuditDeniedCkTypeIds,
    IReadOnlyDictionary<string, string>? OwnedOnlyOwnerAttributes = null,
    bool DefaultDeny = false,
    RtDefaultReadScope? DefaultReadAudit = null)
{
    /// <summary>
    ///     True when the filter restricts anything (an enforcing policy exists or the default reader rule is enforced).
    /// </summary>
    public bool HasEnforcement => DefaultDeny || ProtectedCkTypeIds.Count > 0;

    /// <summary>True when rows of the type are restricted at all (protected by a policy or by the default deny).</summary>
    /// <param name="ckTypeId">Runtime full name of the stored type</param>
    public bool IsProtected(string ckTypeId) => DefaultDeny || ProtectedCkTypeIds.Contains(ckTypeId);

    /// <summary>True when the caller reads every row of the type.</summary>
    /// <param name="ckTypeId">Runtime full name of the stored type</param>
    public bool IsFullyReadable(string ckTypeId) => !IsProtected(ckTypeId) || AllowedCkTypeIds.Contains(ckTypeId);

    /// <summary>True when the caller reads no row of the type (protected, neither allowed nor owned-only).</summary>
    /// <param name="ckTypeId">Runtime full name of the stored type</param>
    public bool IsAlwaysDenied(string ckTypeId) =>
        IsProtected(ckTypeId) && !AllowedCkTypeIds.Contains(ckTypeId) && !OwnedOnlyCkTypeIds.Contains(ckTypeId);

    /// <summary>
    ///     Stable string for the query-result-cache key. Callers with the same allowed/owned type sets and the same
    ///     default reader decision share cache entries; the subject only participates when an owned-only predicate is
    ///     present.
    /// </summary>
    public string ComputeCacheSegment()
    {
        if (!HasEnforcement)
        {
            return string.Empty;
        }

        var allowed = string.Join(",", AllowedCkTypeIds.OrderBy(x => x, StringComparer.Ordinal));
        var owned = string.Join(",", OwnedOnlyCkTypeIds.OrderBy(x => x, StringComparer.Ordinal));
        var prot = string.Join(",", ProtectedCkTypeIds.OrderBy(x => x, StringComparer.Ordinal));
        var subject = OwnedOnlyCkTypeIds.Count > 0 ? SubjectId ?? string.Empty : string.Empty;
        var ownerAttributes = OwnedOnlyOwnerAttributes is { Count: > 0 }
            ? string.Join(",", OwnedOnlyOwnerAttributes.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => $"{x.Key}={x.Value}"))
            : string.Empty;
        // AB#10501: the default reader decision is part of the key, so a default-deny caller never shares an entry
        // with a caller whose allowed set happens to be the same but who reads the unprotected types.
        var defaultDeny = DefaultDeny ? "|dd:1" : string.Empty;
        return $"p:{prot}|a:{allowed}|o:{owned}|s:{subject}|oa:{ownerAttributes}{defaultDeny}";
    }
}

/// <summary>
///     What the default reader rule (<see cref="RtDefaultReadPolicy" />) denies one caller (AB#10501): either every
///     type except <paramref name="ReadableCkTypeIds" /> (a caller outside the broad reader set) or only
///     <paramref name="DeniedCkTypeIds" /> (a caller in the broad reader set that lacks a replacement set, e.g. the
///     System.Identity types). Types an enforced data policy governs are not judged by the rule and appear in neither
///     list.
/// </summary>
/// <param name="AllExceptReadable">True: every type except the readable ones is denied</param>
/// <param name="ReadableCkTypeIds">The open types the caller's roles admit (with <paramref name="AllExceptReadable" />)</param>
/// <param name="DeniedCkTypeIds">The types denied (without <paramref name="AllExceptReadable" />)</param>
/// <param name="EnforcedCkTypeIds">Types an enforced data policy governs: never judged by the rule</param>
public sealed record RtDefaultReadScope(
    bool AllExceptReadable,
    IReadOnlySet<string> ReadableCkTypeIds,
    IReadOnlySet<string> DeniedCkTypeIds,
    IReadOnlySet<string> EnforcedCkTypeIds)
{
    /// <summary>True when the rule denies the caller rows of the type.</summary>
    /// <param name="ckTypeId">Runtime full name of the type</param>
    public bool Denies(string ckTypeId) =>
        !EnforcedCkTypeIds.Contains(ckTypeId) &&
        (AllExceptReadable ? !ReadableCkTypeIds.Contains(ckTypeId) : DeniedCkTypeIds.Contains(ckTypeId));

    /// <summary>True when the rule denies the caller nothing.</summary>
    public bool IsEmpty => !AllExceptReadable && DeniedCkTypeIds.Count == 0;
}

/// <summary>
///     Builds the caller-specific read filter for a tenant. Returns null for system contexts, and for a tenant without
///     policies when the default reader rule (<see cref="RtDefaultReadPolicy" />) admits the caller or is off — the
///     dormant guarantee: query shapes and cache keys stay byte-identical to the pre-permission behavior in that case.
///     A filter that only audits (AuditOnly policies, the default reader rule in AuditOnly) renders no predicate either.
/// </summary>
public interface IDataSecurityFilterFactory
{
    /// <summary>
    ///     Creates the read filter for the caller, or null when nothing must be filtered or audited.
    /// </summary>
    /// <param name="runtimeRepository">Repository of the tenant</param>
    /// <param name="securityContext">The caller</param>
    Task<RtDataSecurityQueryFilter?> CreateAsync(IRuntimeRepository runtimeRepository,
        RtSecurityContext securityContext);
}

/// <summary>
///     Shared helpers for resolving CK type hierarchies against the data-permission model.
/// </summary>
public static class RtDataPermissionCkTypeHelper
{
    /// <summary>
    ///     Returns the canonical names of the type and all its base types (policies targeting a base
    ///     or collection-root type protect derived types). Falls back to the id itself when the type is
    ///     unknown in the tenant's CK cache.
    /// </summary>
    /// <param name="ckCacheService">The CK cache</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="rtCkTypeId">The runtime type id</param>
    public static IReadOnlyList<string> GetSelfAndBaseFullNames(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> rtCkTypeId)
    {
        var names = new List<string> { rtCkTypeId.SemanticVersionedFullName };
        if (!ckCacheService.TryGetRtCkType(tenantId, rtCkTypeId, out var graph) || graph == null)
        {
            return names;
        }

        var baseCkTypeId = graph.DerivedFromCkTypeId;
        while (baseCkTypeId != null)
        {
            names.Add(baseCkTypeId.ToRtCkId().SemanticVersionedFullName);
            if (!ckCacheService.TryGetCkType(tenantId, baseCkTypeId, out var baseGraph) || baseGraph == null)
            {
                break;
            }

            baseCkTypeId = baseGraph.DerivedFromCkTypeId;
        }

        return names;
    }

    /// <summary>
    ///     Returns the effective owner attribute path of a type for owned-only data permissions
    ///     (AB#4978): the CK-model-declared (or inherited) String-terminated attribute path (Record
    ///     segments allowed) identifying the owning subject, or null when ownership is the
    ///     server-stamped rtCreatedBy — including when the type is unknown in the tenant's CK cache
    ///     (fail to the unspoofable default).
    /// </summary>
    /// <param name="ckCacheService">The CK cache</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="rtCkTypeId">The runtime type id</param>
    public static string? GetEffectiveOwnerAttributePath(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> rtCkTypeId)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, rtCkTypeId, out var graph) || graph == null)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(graph.OwnerAttributePath) ? null : graph.OwnerAttributePath;
    }

    /// <summary>
    ///     How the type declares the owner of its records: <see cref="RtOwnerAttributeKind.CreatedBy" />
    ///     without a declared owner attribute or when the type is unknown in the tenant's CK cache (as
    ///     <see cref="GetEffectiveOwnerAttributePath" />), <see cref="RtOwnerAttributeKind.Single" /> for a String
    ///     terminal, <see cref="RtOwnerAttributeKind.Set" /> for a StringArray terminal and
    ///     <see cref="RtOwnerAttributeKind.Unresolved" /> when the declared path does not resolve to either (fail
    ///     closed: no owner, no owner-scoped write of the owner attribute).
    /// </summary>
    /// <param name="ckCacheService">The CK cache</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="rtCkTypeId">The runtime type id</param>
    public static RtOwnerAttributeKind GetOwnerAttributeKind(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> rtCkTypeId)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, rtCkTypeId, out var graph) || graph == null ||
            string.IsNullOrWhiteSpace(graph.OwnerAttributePath))
        {
            return RtOwnerAttributeKind.CreatedBy;
        }

        return GetOwnerAttributeKind(ckCacheService, tenantId, graph, graph.OwnerAttributePath!);
    }

    /// <summary>
    ///     The kind of the terminal of <paramref name="ownerAttributePath" /> on <paramref name="type" />:
    ///     <see cref="RtOwnerAttributeKind.Single" /> (String), <see cref="RtOwnerAttributeKind.Set" /> (StringArray),
    ///     otherwise <see cref="RtOwnerAttributeKind.Unresolved" /> (a missing segment or record, another value type).
    /// </summary>
    /// <param name="ckCacheService">The CK cache (resolves the records the path walks)</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="type">The type the path starts at</param>
    /// <param name="ownerAttributePath">The owner attribute path</param>
    public static RtOwnerAttributeKind GetOwnerAttributeKind(ICkCacheService ckCacheService, string tenantId,
        CkTypeWithAttributesGraph type, string ownerAttributePath)
    {
        var terminal = CkOwnerAttributePath.ResolveTerminal(type, ownerAttributePath,
            recordId => ckCacheService.TryGetCkRecord(tenantId, recordId, out var record) ? record : null);
        return terminal?.ValueType switch
        {
            AttributeValueTypesDto.String => RtOwnerAttributeKind.Single,
            AttributeValueTypesDto.StringArray => RtOwnerAttributeKind.Set,
            _ => RtOwnerAttributeKind.Unresolved
        };
    }

    /// <summary>
    ///     Canonicalizes a CK type id string to the platform's stored/wire form
    ///     (<see cref="RtCkId{TElementId}.SemanticVersionedFullName" /> — element version elided when 1,
    ///     e.g. "Basic/Employee" or "Basic/Employee-2"). Every string comparison in the data-permission
    ///     evaluation uses this one form; parse failures keep the literal so a malformed policy target
    ///     still fails closed against rows carrying that literal type id.
    /// </summary>
    /// <param name="ckTypeId">The CK type id string as entered (policy target)</param>
    public static string CanonicalCkTypeId(string ckTypeId)
    {
        try
        {
            var canonical = new RtCkId<CkTypeId>(ckTypeId).SemanticVersionedFullName;
            return string.IsNullOrEmpty(canonical) ? ckTypeId : canonical;
        }
        catch (ArgumentOutOfRangeException)
        {
            return ckTypeId;
        }
    }
}
