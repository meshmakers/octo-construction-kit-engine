using System.Collections;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     The ownership predicate of owned-only data permissions (AB#4978, owner sets), shared by the engine's
///     write funnel and permission evaluator and by services that check ownership themselves (large binary download).
///     The owner of an entity is the value of the CK-declared owner attribute path, or the server-stamped creator when
///     the type declares none. A String owner attribute holds one owner; a StringArray owner attribute holds an owner
///     set, every element owns the entity. It matches the read filter, which renders an equality on the stored field
///     (MongoDB matches an equality on an array field when any element equals the value).
/// </summary>
public static class RtDataOwnership
{
    /// <summary>
    ///     The owner set of a stored or incoming owner value: a string is a set of one, a list whose elements are all
    ///     non-null strings is the set of its elements (an empty list is an empty set). Anything else (null, a number,
    ///     a list with a null or non-string element, a record) is <c>null</c>: no owner (fail closed).
    /// </summary>
    /// <param name="value">The value at the owner attribute path</param>
    public static IReadOnlySet<string>? ToOwnerSet(object? value)
    {
        switch (value)
        {
            case null:
                return null;
            case string single:
                return new HashSet<string>(StringComparer.Ordinal) { single };
            case IEnumerable enumerable and not RtTypeWithAttributes:
            {
                var owners = new HashSet<string>(StringComparer.Ordinal);
                foreach (var element in enumerable)
                {
                    if (element is not string owner)
                    {
                        return null;
                    }

                    owners.Add(owner);
                }

                return owners;
            }
            default:
                return null;
        }
    }

    /// <summary>
    ///     True when <paramref name="subjectId" /> owns <paramref name="entity" />: it is the stamped creator (no
    ///     declared owner attribute), the string at a String owner attribute, or an element of the list at a
    ///     StringArray owner attribute (<see cref="RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(ICkCacheService, string, CkTypeWithAttributesGraph, string)" />).
    ///     An entity without an owner value or with a value of the other shape, a stored entity without a CK type (or
    ///     with a type the CK cache does not know) under a declared owner path, a path that does not resolve to a String
    ///     or StringArray terminal and a missing subject are never owned (fail closed).
    /// </summary>
    /// <param name="entity">The stored entity</param>
    /// <param name="ckCacheService">The CK cache (resolves the owner path)</param>
    /// <param name="tenantId">The tenant id</param>
    /// <param name="ownerAttributePath">
    ///     The effective owner attribute path
    ///     (<see cref="RtDataPermissionCkTypeHelper.GetEffectiveOwnerAttributePath" />), or <c>null</c> for ownership by
    ///     rtCreatedBy
    /// </param>
    /// <param name="subjectId">The caller's subject id</param>
    public static bool IsOwnedBy(RtEntity entity, ICkCacheService ckCacheService, string tenantId,
        string? ownerAttributePath, string? subjectId)
    {
        if (subjectId == null)
        {
            return false;
        }

        if (ownerAttributePath == null)
        {
            return entity.RtCreatedBy != null && entity.RtCreatedBy == subjectId;
        }

        if (entity.CkTypeId == null || !ckCacheService.TryGetRtCkType(tenantId, entity.CkTypeId, out var type) ||
            type == null)
        {
            return false;
        }

        // The declared value type decides the shape: a String owner attribute holds one owner (a stored list is no
        // owner), a StringArray owner attribute holds an owner set (a stored single string is no owner set). A path
        // that does not resolve to either owns nothing; it never falls back to another rule (fail closed).
        var kind = RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(ckCacheService, tenantId, type,
            ownerAttributePath);
        var value = entity.GetAttributeValueByAccessPath(ckCacheService, tenantId, ownerAttributePath);
        return kind switch
        {
            RtOwnerAttributeKind.Single => value is string owner && owner == subjectId,
            RtOwnerAttributeKind.Set => value is not string && ToOwnerSet(value) is { } owners &&
                                        owners.Contains(subjectId),
            _ => false
        };
    }
}
