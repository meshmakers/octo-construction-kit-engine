namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     How a CK type declares the owner of its records for owned-only data permissions
///     (<see cref="RtDataPermissionCkTypeHelper.GetOwnerAttributeKind(Meshmakers.Octo.ConstructionKit.Contracts.Services.ICkCacheService, string, Meshmakers.Octo.ConstructionKit.Contracts.RtCkId{Meshmakers.Octo.ConstructionKit.Contracts.CkTypeId})" />).
/// </summary>
public enum RtOwnerAttributeKind
{
    /// <summary>
    ///     No declared owner attribute (or the type is unknown in the CK cache): the owner is the server-stamped
    ///     creator (<c>rtCreatedBy</c>).
    /// </summary>
    CreatedBy,

    /// <summary>
    ///     The owner attribute path ends in a String attribute: one owner.
    /// </summary>
    Single,

    /// <summary>
    ///     The owner attribute path ends in a StringArray attribute: an owner set, every element owns the record.
    /// </summary>
    Set,

    /// <summary>
    ///     An owner attribute path is declared but cannot be resolved to a String or StringArray terminal in the CK
    ///     cache (a missing segment or record, another value type). Nobody owns such a record and no owner-scoped
    ///     writer may write its owner attribute (fail closed); it never falls back to another rule.
    /// </summary>
    Unresolved
}
