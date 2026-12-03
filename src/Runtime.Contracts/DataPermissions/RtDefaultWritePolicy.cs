namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     How the default writer rule treats a write that no data policy and no <c>writeAccess</c> governs.
/// </summary>
public enum RtDefaultWriteMode
{
    /// <summary>The rule is not evaluated; such a write passes as before.</summary>
    Off,

    /// <summary>
    ///     A write that <see cref="Enforce" /> would refuse passes, and the refusal is logged and published as an
    ///     audit event (subject, principal kind, roles, type, operation and path, never a token).
    /// </summary>
    AuditOnly,

    /// <summary>A write of a principal that holds no role of the type's writer set is refused.</summary>
    Enforce
}

/// <summary>
///     The default writer rule for writes that no data policy and no <c>writeAccess</c> governs: a non-system principal
///     writes (creates, updates, deletes, changes an association of) an entity of such a type only when it holds a role
///     of the type's writer set. The set is <see cref="Roles" /> plus the roles of the type's CK model in
///     <see cref="RolesByModel" />. Types with an enforced data policy keep their policy, types with <c>writeAccess</c>
///     keep it, and system sessions are never judged.
/// </summary>
public sealed class RtDefaultWritePolicy
{
    /// <summary>The roles every type admits by default.</summary>
    public static readonly IReadOnlyList<string> DefaultRoles =
        ["TenantManagement", "Development", "DataModelManagement", "CommunicationManagement"];

    /// <summary>The roles the types of one CK model admit in addition, by default.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultRolesByModel =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["System.UI"] = ["DashboardManagement"],
            ["System.Bot"] = ["BotManagement"],
            ["System.Reporting"] = ["ReportingManagement"]
        };

    /// <summary>The rule with the default roles in <see cref="RtDefaultWriteMode.AuditOnly" />.</summary>
    public static readonly RtDefaultWritePolicy Default =
        new(RtDefaultWriteMode.AuditOnly, DefaultRoles, DefaultRolesByModel);

    /// <summary>The rule switched off.</summary>
    public static readonly RtDefaultWritePolicy Off = new(RtDefaultWriteMode.Off, DefaultRoles, DefaultRolesByModel);

    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _rolesByModel;

    /// <summary>Creates a rule.</summary>
    /// <param name="mode">Off, AuditOnly or Enforce</param>
    /// <param name="roles">The roles every type admits</param>
    /// <param name="rolesByModel">The roles the types of a CK model (key: model id without version) admit in addition</param>
    public RtDefaultWritePolicy(RtDefaultWriteMode mode, IEnumerable<string> roles,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByModel = null)
    {
        Mode = mode;
        Roles = new HashSet<string>(roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()),
            StringComparer.Ordinal);
        _rolesByModel = (rolesByModel ?? new Dictionary<string, IReadOnlyList<string>>())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
            .ToDictionary(kv => kv.Key.Trim(),
                kv => (IReadOnlySet<string>)new HashSet<string>(
                    kv.Value.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()), StringComparer.Ordinal),
                StringComparer.Ordinal);
    }

    /// <summary>The mode.</summary>
    public RtDefaultWriteMode Mode { get; }

    /// <summary>The roles every type admits.</summary>
    public IReadOnlySet<string> Roles { get; }

    /// <summary>The roles the types of a CK model admit in addition, by model id without version.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> RolesByModel => _rolesByModel;

    /// <summary>
    ///     The writer set of a type whose own CK model and the models of its base types are
    ///     <paramref name="ckModelIds" />, sorted (for messages and logs).
    /// </summary>
    /// <param name="ckModelIds">CK model ids without version, e.g. <c>System.UI</c></param>
    public IReadOnlyList<string> WriterRolesOf(IEnumerable<string> ckModelIds)
    {
        var roles = new SortedSet<string>(Roles, StringComparer.Ordinal);
        foreach (var ckModelId in ckModelIds)
        {
            if (_rolesByModel.TryGetValue(ckModelId, out var modelRoles))
            {
                roles.UnionWith(modelRoles);
            }
        }

        return roles.ToList();
    }

    /// <summary>
    ///     True when one of <paramref name="callerRoles" /> is in the writer set of a type whose own CK model and the
    ///     models of its base types are <paramref name="ckModelIds" /> (a type that derives from a System.UI type is
    ///     written by the System.UI roles as well).
    /// </summary>
    /// <param name="ckModelIds">CK model ids without version, e.g. <c>System.UI</c></param>
    /// <param name="callerRoles">The role names of the caller</param>
    public bool Admits(IEnumerable<string> ckModelIds, IEnumerable<string> callerRoles)
    {
        var roles = callerRoles as IReadOnlyCollection<string> ?? callerRoles.ToList();
        if (roles.Any(Roles.Contains))
        {
            return true;
        }

        foreach (var ckModelId in ckModelIds)
        {
            if (_rolesByModel.TryGetValue(ckModelId, out var modelRoles) && roles.Any(modelRoles.Contains))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
///     Configuration of the default writer rule (<see cref="RtDefaultWritePolicy" />), section
///     <see cref="SectionName" />. A host sets the mode per cluster, e.g. with the environment variable
///     <c>DataPermissions__DefaultWriters__Mode=Enforce</c>. A list left unset keeps its default; a list that is set
///     replaces the default.
/// </summary>
public sealed class RtDefaultWriteOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "DataPermissions:DefaultWriters";

    /// <summary>Off, AuditOnly (default) or Enforce.</summary>
    public RtDefaultWriteMode Mode { get; set; } = RtDefaultWriteMode.AuditOnly;

    /// <summary>The roles every type admits; unset keeps <see cref="RtDefaultWritePolicy.DefaultRoles" />.</summary>
    public string[]? Roles { get; set; }

    /// <summary>
    ///     The roles the types of a CK model admit in addition, by model id without version; unset keeps
    ///     <see cref="RtDefaultWritePolicy.DefaultRolesByModel" />.
    /// </summary>
    public Dictionary<string, string[]>? RolesByModel { get; set; }

    /// <summary>The rule these options describe.</summary>
    public RtDefaultWritePolicy ToPolicy()
    {
        var rolesByModel = RolesByModel == null
            ? RtDefaultWritePolicy.DefaultRolesByModel
            : RolesByModel.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)(kv.Value ?? []),
                StringComparer.Ordinal);
        return new RtDefaultWritePolicy(Mode, Roles ?? (IEnumerable<string>)RtDefaultWritePolicy.DefaultRoles,
            rolesByModel);
    }
}
