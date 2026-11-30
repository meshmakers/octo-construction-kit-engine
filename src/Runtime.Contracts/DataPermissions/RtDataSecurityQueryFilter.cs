using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories;

namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     A caller-specific, tenant-global read filter derived from the policy table (AB#4973). All type
///     ids are runtime full names ("Model/Type"), expanded to concrete derived types, so the filter
///     applies uniformly to any entity row — root queries, association stages and navigation lookups:
///     a row passes when its type is unprotected, allowed, or owned-only and created by the caller.
/// </summary>
/// <param name="ProtectedCkTypeIds">All concrete type ids any enforcing policy protects</param>
/// <param name="AllowedCkTypeIds">Protected types the caller may fully read</param>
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
///     <paramref name="SubjectId" />; a StringArray (owner set, AB#9436) matches when any element is the subject.
/// </param>
public sealed record RtDataSecurityQueryFilter(
    IReadOnlyCollection<string> ProtectedCkTypeIds,
    IReadOnlyCollection<string> AllowedCkTypeIds,
    IReadOnlyCollection<string> OwnedOnlyCkTypeIds,
    string? SubjectId,
    IReadOnlyCollection<string> AuditDeniedCkTypeIds,
    IReadOnlyDictionary<string, string>? OwnedOnlyOwnerAttributes = null)
{
    /// <summary>
    ///     True when the filter restricts anything (at least one enforcing policy exists).
    /// </summary>
    public bool HasEnforcement => ProtectedCkTypeIds.Count > 0;

    /// <summary>
    ///     Stable string for the query-result-cache key. Callers with the same allowed/owned type sets
    ///     share cache entries; the subject only participates when an owned-only predicate is present.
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
        return $"p:{prot}|a:{allowed}|o:{owned}|s:{subject}|oa:{ownerAttributes}";
    }
}

/// <summary>
///     Builds the caller-specific read filter for a tenant. Returns null for system contexts and for
///     tenants without policies — the dormant guarantee: query shapes and cache keys stay byte-identical
///     to the pre-permission behavior in that case.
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
    ///     True when the effective owner attribute of the type ends in a StringArray attribute (AB#9436): the
    ///     entity has an owner set, every element owns it. False for a String owner attribute, for ownership by
    ///     rtCreatedBy and when the type or the path cannot be resolved in the tenant's CK cache (then the single-owner
    ///     rule applies, which never accepts a list as owner value: fail closed).
    /// </summary>
    /// <param name="ckCacheService">The CK cache</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="rtCkTypeId">The runtime type id</param>
    public static bool IsOwnerAttributeMultiValued(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> rtCkTypeId)
    {
        if (!ckCacheService.TryGetRtCkType(tenantId, rtCkTypeId, out var graph) || graph == null ||
            string.IsNullOrWhiteSpace(graph.OwnerAttributePath))
        {
            return false;
        }

        return CkOwnerAttributePath.IsMultiValued(graph, graph.OwnerAttributePath!,
            recordId => ckCacheService.TryGetCkRecord(tenantId, recordId, out var record) ? record : null);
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
