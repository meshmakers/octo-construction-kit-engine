namespace Meshmakers.Octo.Runtime.Contracts.Exchange;

/// <summary>
///     Who initiated an RT import and which restrictions apply to it (AB#6392). RT imports run on a system
///     session (replace semantics, creator stamping and the preserve pass stay as they are), so the identity of
///     a user who triggered the import through the API is lost on the way through the job queue. This context
///     carries the initiating caller into <see cref="IImportRtModelCommand" />: it adds the blueprint-lock
///     protection, the type write restriction (<c>writeAccess</c>) and the caller's data-permission write rules, judged
///     by <see cref="Roles" /> (none passed: judged as a caller without roles, fail closed). Blueprint install/update, forced re-apply and CK-model
///     migrations call the command without a context and are unchanged.
/// </summary>
public sealed record RtImportCallerContext
{
    /// <summary>
    ///     Subject id of the initiating caller (user <c>sub</c> claim or client id). Null when the queue message
    ///     carried none (e.g. produced by an older service) — the protection is applied nevertheless.
    /// </summary>
    public string? SubjectId { get; init; }

    /// <summary>
    ///     True when the import was initiated by a user or client through an API route: entities of CK types that
    ///     opted in to the blueprint-lock protection (data policy attribute <c>ProtectBlueprintLocked</c>) cannot
    ///     be overwritten when they are locked by a blueprint, and the blueprint bookkeeping attributes of the
    ///     file are stripped. System flows leave this false.
    /// </summary>
    public bool EnforceBlueprintLock { get; init; }

    /// <summary>
    ///     AB#8574: the kind of principal that initiated the import. Entities (and association edges) of a type with a
    ///     <c>writeAccess</c> block are refused unless this kind or <see cref="WriteChannel" /> is admitted by the block;
    ///     <see cref="RtPrincipalKind.Unknown" /> is refused (fail closed). Types without the block ignore it.
    /// </summary>
    public RtPrincipalKind PrincipalKind { get; init; } = RtPrincipalKind.Unknown;

    /// <summary>
    ///     AB#8574: the trusted in-process write channel of the import, set only by service code (never from caller
    ///     input), see <see cref="RtSecurityContext.WriteChannel" />.
    /// </summary>
    public string? WriteChannel { get; init; }

    /// <summary>
    ///     The role names of the initiating caller (from its token). The import applies the caller's
    ///     data-permission write rules per CK type, as the repository write funnel does for a mutation (an association
    ///     edge is a write of its origin; a stored record of a derived type is judged by the stricter access): a type the caller
    ///     may not write is refused (message 4973); under an owned-only Write grant a stored entity must be owned by the
    ///     caller (4973) and the owner value the import writes must be the caller (10106). Null when the producer does not
    ///     pass roles (an older producer or queued job): the caller is then judged as a caller without roles (fail closed,
    ///     AB#10108), so every type with an enforced write policy is refused, and a warning is logged.
    /// </summary>
    public IReadOnlyCollection<string>? Roles { get; init; }

    /// <summary>
    ///     AB#10592: the OAuth client the initiating caller's token was issued to (its <c>client_id</c> claim), the way the
    ///     import's service log lines name the caller (<see cref="RtSecurityContext.ClientId" />); never its <c>sub</c>.
    ///     Null when the producer did not pass one (an older producer or queued job): the lines then name the client
    ///     <c>none</c>. Grants nothing.
    /// </summary>
    public string? ClientId { get; init; }

    /// <summary>
    ///     Returns a copy of this context that names the caller's OAuth client <paramref name="clientId" /> in the
    ///     import's log lines; a value <see cref="RtLoggableCaller.ClientIdOrNull" /> refuses is dropped (AB#10592).
    /// </summary>
    /// <param name="clientId">The token's <c>client_id</c>, or null</param>
    public RtImportCallerContext WithClientId(string? clientId)
    {
        return this with { ClientId = RtLoggableCaller.ClientIdOrNull(clientId) };
    }

    /// <summary>
    ///     Creates the context of an import initiated by a user or client through an API route. A missing subject
    ///     never turns the import into a system import: the protection is applied regardless.
    /// </summary>
    /// <param name="subjectId">Subject id of the caller, if known</param>
    public static RtImportCallerContext UserInitiated(string? subjectId)
    {
        return new RtImportCallerContext { SubjectId = subjectId, EnforceBlueprintLock = true };
    }

    /// <summary>
    ///     Creates the context of an import initiated by a user or client through an API route whose principal kind is
    ///     known (AB#8574).
    /// </summary>
    /// <param name="subjectId">Subject id of the caller, if known</param>
    /// <param name="principalKind">Whether the caller is a signed-in user or a client-credentials service</param>
    public static RtImportCallerContext UserInitiated(string? subjectId, RtPrincipalKind principalKind)
    {
        return UserInitiated(subjectId) with { PrincipalKind = principalKind };
    }

    /// <summary>
    ///     Creates the context of an import initiated by a user or client through an API route whose principal kind and
    ///     roles are known: the import then applies the caller's data-permission write rules.
    /// </summary>
    /// <param name="subjectId">Subject id of the caller, if known</param>
    /// <param name="principalKind">Whether the caller is a signed-in user or a client-credentials service</param>
    /// <param name="roles">Role names from the caller's token (an empty list is a caller without roles)</param>
    public static RtImportCallerContext UserInitiated(string? subjectId, RtPrincipalKind principalKind,
        IEnumerable<string> roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        return UserInitiated(subjectId, principalKind) with { Roles = roles.ToArray() };
    }
}

/// <summary>
///     What the blueprint-lock protection did during user-initiated imports of one command instance (AB#6392).
/// </summary>
/// <param name="StrippedAttributeCount">
///     Number of blueprint bookkeeping attribute values (<c>RtBlueprintLocked</c>, <c>RtBlueprintSource</c>,
///     <c>RtBlueprintAppliedAt</c>) removed from incoming entities of opted-in types.
/// </param>
/// <param name="StrippedEntityCount">Number of incoming entities that carried at least one such value.</param>
/// <param name="AuditedViolationCount">
///     Number of incoming entities that overwrote a blueprint-locked entity under an AuditOnly policy
///     (written, audited, not blocked).
/// </param>
public sealed record RtImportBlueprintLockSummary(int StrippedAttributeCount, int StrippedEntityCount,
    int AuditedViolationCount)
{
    /// <summary>Nothing stripped, nothing audited.</summary>
    public static readonly RtImportBlueprintLockSummary Empty = new(0, 0, 0);

    /// <summary>True when the import produced a warning-worthy result.</summary>
    public bool HasFindings => StrippedAttributeCount > 0 || AuditedViolationCount > 0;
}
