using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;

namespace Meshmakers.Octo.Runtime.Engine.Security;

/// <summary>
///     The single implementation of the entity-level data-permission rules (AB#7035) that
///     <see cref="DataPermissionWriteGuard" /> (repository write funnel) and
///     <see cref="RtDataPermissionEvaluator" /> (public check API) both use: type classification per
///     action (enforcement and audit view), the ownership predicate and the audit signal. The read filter
///     (<see cref="DataSecurityFilterFactory" />) classifies with the same
///     <see cref="RtDataAccessEvaluator" /> and renders the same ownership predicate into the query.
/// </summary>
internal static class DataPermissionRules
{
    internal static TypeAccess ClassifyType(ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> ckTypeId, RtDataPolicyTable policyTable, RtSecurityContext securityContext)
    {
        var selfAndBase = RtDataPermissionCkTypeHelper.GetSelfAndBaseFullNames(ckCacheService, tenantId, ckTypeId);
        return ClassifyType(selfAndBase, policyTable, securityContext);
    }

    internal static TypeAccess ClassifyType(IReadOnlyCollection<string> selfAndBase, RtDataPolicyTable policyTable,
        RtSecurityContext securityContext)
    {
        return new TypeAccess(
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Write, securityContext, false),
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Delete, securityContext, false),
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Write, securityContext, true),
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Delete, securityContext, true),
            RtDataAccessEvaluator.ClassifyBlueprintLockProtection(policyTable, selfAndBase, securityContext),
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Read, securityContext, false),
            RtDataAccessEvaluator.Classify(policyTable, selfAndBase, RtDataAction.Read, securityContext, true));
    }

    /// <summary>
    ///     Ownership predicate for owned-only grants (AB#4978): the owner is the value of the CK-declared
    ///     owner attribute path, or the stamped creator when the type declares none; a StringArray owner attribute is an
    ///     owner set and every element owns the entity (<see cref="RtDataOwnership" />). Entities without an
    ///     owner value are never owned (fail closed). A stored entity without a CK type cannot be resolved along a declared
    ///     owner attribute path, so it is never owned either (AB#10108; before, the path lookup threw).
    /// </summary>
    internal static bool IsOwnedBy(RtEntity entity, ICkCacheService ckCacheService, string tenantId,
        string? ownerAttributePath, RtSecurityContext securityContext)
    {
        return RtDataOwnership.IsOwnedBy(entity, ckCacheService, tenantId, ownerAttributePath,
            securityContext.SubjectId);
    }

    /// <summary>
    ///     Message number of the refusal of an owner value that is not the caller under an owned-only Write grant
    ///     Distinct from 4973 (missing grant, or the stored owner is not the caller).
    /// </summary>
    internal const int OwnerValueMessageNumber = 10106;

    /// <summary>
    ///     True when a change of an entity carries the owner attribute: an insert and a replace always do
    ///     (a replace rewrites the whole document, so an omitted owner is removed); an update only when its payload
    ///     contains the top-level attribute of <paramref name="ownerAttributePath" /> (for <c>Owner.UserId</c> the
    ///     <c>Owner</c> record, which an update writes as a whole).
    /// </summary>
    internal static bool ChangeCarriesOwner(EntityModOptions modOption, RtEntity? payload, string ownerAttributePath)
    {
        if (modOption is EntityModOptions.Insert or EntityModOptions.Replace)
        {
            return true;
        }

        return payload != null && payload.Attributes.ContainsKey(OwnerPathSegments(ownerAttributePath)[0]);
    }

    /// <summary>
    ///     The owner value a change writes: the string at <paramref name="ownerAttributePath" /> of the
    ///     incoming entity, walked over its own attributes and nested records without the CK cache (the compiler
    ///     admits a String or StringArray terminal reached through records; this is the String rule). A missing segment, a value
    ///     of another shape or a missing payload yields null, which is never the caller (fail closed).
    /// </summary>
    internal static string? GetIncomingOwnerValue(RtTypeWithAttributes? payload, string ownerAttributePath)
    {
        return GetIncomingRawValue(payload, ownerAttributePath) as string;
    }

    /// <summary>
    ///     The owner set a change writes to a StringArray owner attribute: the list at
    ///     <paramref name="ownerAttributePath" /> of the incoming entity, as a set. A single string, a list with a
    ///     non-string element, a missing segment or a missing payload yields null, which never passes (fail closed).
    /// </summary>
    internal static IReadOnlySet<string>? GetIncomingOwnerSet(RtTypeWithAttributes? payload, string ownerAttributePath)
    {
        var value = GetIncomingRawValue(payload, ownerAttributePath);
        return value is string ? null : RtDataOwnership.ToOwnerSet(value);
    }

    private static object? GetIncomingRawValue(RtTypeWithAttributes? payload, string ownerAttributePath)
    {
        object? current = payload;
        foreach (var segment in OwnerPathSegments(ownerAttributePath))
        {
            if (current is not RtTypeWithAttributes withAttributes ||
                !withAttributes.Attributes.TryGetValue(segment, out current))
            {
                return null;
            }
        }

        return current;
    }

    /// <summary>
    ///     The stored owner set of an entity under a StringArray owner attribute, or null when there is no stored entity,
    ///     it has no CK type or no owner value.
    /// </summary>
    internal static IReadOnlySet<string>? GetStoredOwnerSet(RtEntity? storedEntity, ICkCacheService ckCacheService,
        string tenantId, string ownerAttributePath)
    {
        if (storedEntity?.CkTypeId == null)
        {
            return null;
        }

        return RtDataOwnership.ToOwnerSet(
            storedEntity.GetAttributeValueByAccessPath(ckCacheService, tenantId, ownerAttributePath));
    }

    /// <summary>
    ///     The owner-set rule of an owned-only Write grant on a type with a StringArray owner attribute: a
    ///     change that carries the owner attribute may not change the owner set. On insert (or when there is no stored
    ///     owner set to keep) the incoming set must be exactly {caller}; on update or replace it must equal the stored
    ///     set, order and duplicates ignored. Whether the caller is in the stored set is the ownership check's concern.
    /// </summary>
    internal static bool IncomingOwnerSetIsAllowed(EntityModOptions modOption, RtEntity? payload,
        string ownerAttributePath, IReadOnlySet<string>? storedOwners, RtSecurityContext securityContext)
    {
        if (!ChangeCarriesOwner(modOption, payload, ownerAttributePath))
        {
            return true;
        }

        var incoming = GetIncomingOwnerSet(payload, ownerAttributePath);
        if (incoming == null || securityContext.SubjectId == null)
        {
            return false;
        }

        if (modOption == EntityModOptions.Insert || storedOwners == null)
        {
            return incoming.Count == 1 && incoming.Contains(securityContext.SubjectId);
        }

        return incoming.SetEquals(storedOwners);
    }

    /// <summary>
    ///     The new-owner rule of an owned-only Write grant: a change that carries the owner attribute must
    ///     name the caller as owner. Types without a declared owner attribute (owner = <c>RtCreatedBy</c>) pass here;
    ///     the write funnel stamps the creator server-side.
    /// </summary>
    internal static bool IncomingOwnerIsCaller(EntityModOptions modOption, RtEntity? payload,
        string? ownerAttributePath, RtSecurityContext securityContext)
    {
        if (ownerAttributePath == null || !ChangeCarriesOwner(modOption, payload, ownerAttributePath))
        {
            return true;
        }

        var owner = GetIncomingOwnerValue(payload, ownerAttributePath);
        return owner != null && owner == securityContext.SubjectId;
    }

    /// <summary>
    ///     The refusal (message 4973) of a change to a stored entity that has no CK type under an owner-scoped grant on a
    ///     type with a declared owner attribute: its owner cannot be judged, so it is never the caller's (AB#10108).
    /// </summary>
    internal static OperationMessage UntypedStoredEntityRefused(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId)
    {
        return new OperationMessage(MessageLevel.Error, $"{ckTypeId}@{rtId}", 4973,
            $"Access denied: the stored entity '{ckTypeId.SemanticVersionedFullName}@{rtId}' has no CK type, so its " +
            "owner cannot be judged; it cannot be changed under an owner-scoped data permission.");
    }

    internal static OperationMessage OwnerValueRefused(RtCkId<CkTypeId> ckTypeId, OctoObjectId? rtId,
        string ownerAttributePath, bool ownerSet = false)
    {
        return new OperationMessage(MessageLevel.Error, $"{ckTypeId}@{rtId}", OwnerValueMessageNumber,
            ownerSet
                ? $"Access denied: the owner-scoped data permission 'Write' on '{ckTypeId.SemanticVersionedFullName}' " +
                  $"cannot change the owner list '{ownerAttributePath}'; a new entity must list only the caller, a " +
                  "change must keep the stored owners."
                : $"Access denied: the owner-scoped data permission 'Write' on '{ckTypeId.SemanticVersionedFullName}' " +
                  $"only allows the caller as owner; '{ownerAttributePath}' must name the caller and cannot be changed " +
                  "to another subject.");
    }

    private static string[] OwnerPathSegments(string ownerAttributePath)
    {
        return ownerAttributePath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(segment => segment.ToPascalCase()).ToArray();
    }

    internal static Task PublishWriteAuditAsync(IAuditEventSink? auditEventSink, string tenantId,
        RtSecurityContext securityContext, RtCkId<CkTypeId> ckTypeId, RtDataAction action)
    {
        return DataPermissionAudit.PublishWriteViolationAsync(auditEventSink, tenantId, securityContext.SubjectId,
            ckTypeId.SemanticVersionedFullName, action, clientId: securityContext.ClientId);
    }

    /// <summary>
    ///     AuditOnly counterpart of the visibility rule of the write funnel (AB#7126): the caller changed an
    ///     existing entity that an AuditOnly read policy would hide from it. Same event type as the other
    ///     write violations.
    /// </summary>
    internal static Task PublishWriteVisibilityAuditAsync(IAuditEventSink? auditEventSink, string tenantId,
        RtSecurityContext securityContext, RtCkId<CkTypeId> ckTypeId, RtDataAction action)
    {
        return DataPermissionAudit.PublishWriteViolationAsync(auditEventSink, tenantId, securityContext.SubjectId,
            ckTypeId.SemanticVersionedFullName, action, entityNotVisible: true, clientId: securityContext.ClientId);
    }

    internal static Task PublishReadAuditAsync(IAuditEventSink? auditEventSink, string tenantId,
        RtSecurityContext securityContext, RtCkId<CkTypeId> ckTypeId)
    {
        return DataPermissionAudit.PublishReadViolationAsync(auditEventSink, tenantId, securityContext.SubjectId,
            ckTypeId.SemanticVersionedFullName, DataPermissionAudit.Actions.Read, securityContext.ClientId);
    }

    internal sealed record TypeAccess(
        RtDataAccessLevel EnforcedWrite,
        RtDataAccessLevel EnforcedDelete,
        RtDataAccessLevel AuditWrite,
        RtDataAccessLevel AuditDelete,
        RtBlueprintLockProtection BlueprintLock,
        RtDataAccessLevel EnforcedRead,
        RtDataAccessLevel AuditRead);
}
