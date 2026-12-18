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

    /// <summary>
    ///     The replacement writer sets of single CK types (key: <c>Model/Type</c> without versions), by default: the
    ///     System.Communication types that decide what a deploy installs or where it goes are written only by
    ///     <c>CommunicationManagement</c> or <c>TenantManagement</c>. An entry applies to the type and every type derived
    ///     from it.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultRolesByType =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["System.Communication/DeployableWorkload"] = ["CommunicationManagement", "TenantManagement"],
            ["System.Communication/DeploymentSite"] = ["CommunicationManagement", "TenantManagement"],
            ["System.Communication/HelmRepositoryConfiguration"] = ["CommunicationManagement", "TenantManagement"],
            ["System.Communication/ServiceAccountConfiguration"] = ["CommunicationManagement", "TenantManagement"],
            ["System.Communication/AiConfiguration"] = ["CommunicationManagement", "TenantManagement"],
            ["System.Communication/McpConfiguration"] = ["CommunicationManagement", "TenantManagement"]
        };

    /// <summary>
    ///     The types that decide which account a pipeline uses and where its tokens go. Their writer sets are enforced
    ///     whatever <see cref="TypeRolesMode" /> and <see cref="TypeRolesModeByType" /> say, every rule carries them (also
    ///     one built without replacement writer sets), and a configured set for one of them can only narrow
    ///     <see cref="TokenDecidingWriterRoles" />.
    /// </summary>
    public static readonly IReadOnlyList<string> TokenDecidingTypes =
    [
        "System.Communication/AiConfiguration",
        "System.Communication/McpConfiguration",
        "System.Communication/ServiceAccountConfiguration"
    ];

    /// <summary>The roles that may at most write a <see cref="TokenDecidingTypes" /> type.</summary>
    public static readonly IReadOnlyList<string> TokenDecidingWriterRoles = ["CommunicationManagement", "TenantManagement"];

    /// <summary>
    ///     The rule with the default roles in <see cref="RtDefaultWriteMode.AuditOnly" />, the default replacement writer
    ///     sets in <see cref="RtDefaultWriteMode.AuditOnly" />.
    /// </summary>
    public static readonly RtDefaultWritePolicy Default =
        new(RtDefaultWriteMode.AuditOnly, DefaultRoles, DefaultRolesByModel, DefaultRolesByType,
            RtDefaultWriteMode.AuditOnly);

    /// <summary>The rule switched off, except the enforced <see cref="TokenDecidingTypes" /> entries.</summary>
    public static readonly RtDefaultWritePolicy Off = new(RtDefaultWriteMode.Off, DefaultRoles, DefaultRolesByModel);

    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _rolesByModel;
    private readonly IReadOnlyDictionary<(string ModelId, string TypeName), IReadOnlySet<string>> _rolesByType;
    private readonly IReadOnlyDictionary<(string ModelId, string TypeName), RtDefaultWriteMode> _typeRolesModeByType;

    /// <summary>Creates a rule.</summary>
    /// <param name="mode">Off, AuditOnly or Enforce</param>
    /// <param name="roles">The roles every type admits</param>
    /// <param name="rolesByModel">The roles the types of a CK model (key: model id without version) admit in addition</param>
    /// <param name="rolesByType">
    ///     Replacement writer sets of single types (key: <c>Model/Type</c>; a model version <c>@2</c> and an element
    ///     version <c>-1</c> are ignored); none by default. The <see cref="TokenDecidingTypes" /> entries are always added
    ///     and an entry given for one of them only narrows <see cref="TokenDecidingWriterRoles" />
    /// </param>
    /// <param name="typeRolesMode">The mode of the replacement writer sets; <see cref="RtDefaultWriteMode.Off" /> by default</param>
    /// <param name="typeRolesModeByType">
    ///     The mode of single replacement entries (same keys as <paramref name="rolesByType" />), replacing
    ///     <paramref name="typeRolesMode" /> for that entry only; none by default. The <see cref="TokenDecidingTypes" />
    ///     entries are always <see cref="RtDefaultWriteMode.Enforce" />, whatever <paramref name="mode" />,
    ///     <paramref name="typeRolesMode" /> or this map say
    /// </param>
    public RtDefaultWritePolicy(RtDefaultWriteMode mode, IEnumerable<string> roles,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByModel = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByType = null,
        RtDefaultWriteMode typeRolesMode = RtDefaultWriteMode.Off,
        IReadOnlyDictionary<string, RtDefaultWriteMode>? typeRolesModeByType = null)
    {
        var undefined = new List<string>();
        Mode = DefinedOrEnforce(mode, "Mode", undefined);
        TypeRolesMode = DefinedOrEnforce(typeRolesMode, "TypeRolesMode", undefined);
        Roles = new HashSet<string>(roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()),
            StringComparer.Ordinal);
        _rolesByModel = (rolesByModel ?? new Dictionary<string, IReadOnlyList<string>>())
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
            .ToDictionary(kv => kv.Key.Trim(), kv => ToRoleSet(kv.Value), StringComparer.Ordinal);
        var byType = new Dictionary<(string, string), IReadOnlySet<string>>();
        foreach (var (key, value) in rolesByType ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            // Fail closed: a set map replaces the default entries, so a silently dropped misspelt key would remove a
            // protection without a trace.
            byType[ParseTypeKeyOrThrow(key, "RolesByType")] = ToRoleSet(value);
        }

        var modeByType = new Dictionary<(string, string), RtDefaultWriteMode>();
        foreach (var (key, value) in typeRolesModeByType ?? new Dictionary<string, RtDefaultWriteMode>())
        {
            modeByType[ParseTypeKeyOrThrow(key, "TypeRolesModeByType")] =
                DefinedOrEnforce(value, $"TypeRolesModeByType:{key}", undefined);
        }

        BoundTokenDecidingTypes(byType, modeByType);
        _rolesByType = byType;
        _typeRolesModeByType = modeByType;
        UndefinedModeSettings = undefined;
    }

    /// <summary>
    ///     The settings (names only, no values) whose mode was not Off, AuditOnly or Enforce, e.g. a numeric value an
    ///     environment variable bound; each was taken as Enforce (fail closed). The host logs them at start.
    /// </summary>
    public IReadOnlyList<string> UndefinedModeSettings { get; }

    private static RtDefaultWriteMode DefinedOrEnforce(RtDefaultWriteMode mode, string setting, List<string> undefined)
    {
        if (Enum.IsDefined(mode))
        {
            return mode;
        }

        undefined.Add(setting);
        return RtDefaultWriteMode.Enforce;
    }

    /// <summary>The mode.</summary>
    public RtDefaultWriteMode Mode { get; }

    /// <summary>
    ///     The mode of the replacement writer sets (<see cref="RolesByType" />), staged on its own: with the broad rule in
    ///     Enforce the narrowing can still run in AuditOnly. A caller that holds no role of the broad writer set either
    ///     is judged by the stricter of the two modes.
    /// </summary>
    public RtDefaultWriteMode TypeRolesMode { get; }

    /// <summary>The replacement writer sets by (model id, type name), both without versions.</summary>
    public IReadOnlyDictionary<(string ModelId, string TypeName), IReadOnlySet<string>> RolesByType => _rolesByType;

    /// <summary>
    ///     The modes of single replacement entries that differ from <see cref="TypeRolesMode" />, by (model id, type
    ///     name). A host raises one entry to Enforce without arming the others (asset repository:
    ///     <c>CommunicationWriteAuthorization:Mode</c> for the communication entries). The
    ///     <see cref="TokenDecidingTypes" /> entries are always <see cref="RtDefaultWriteMode.Enforce" /> and cannot be
    ///     staged or switched off.
    /// </summary>
    public IReadOnlyDictionary<(string ModelId, string TypeName), RtDefaultWriteMode> TypeRolesModeByType =>
        _typeRolesModeByType;

    /// <summary>The mode of one replacement entry: its own mode, else <see cref="TypeRolesMode" />.</summary>
    public RtDefaultWriteMode TypeRolesModeOf((string ModelId, string TypeName) typeKey) =>
        _typeRolesModeByType.TryGetValue(typeKey, out var mode) ? mode : TypeRolesMode;

    /// <summary>True when at least one replacement entry is evaluated (its mode is not Off).</summary>
    public bool HasActiveTypeRoles => _rolesByType.Keys.Any(k => TypeRolesModeOf(k) != RtDefaultWriteMode.Off);

    /// <summary>
    ///     The replacement entries that apply to a type whose self-and-base chain is <paramref name="selfAndBase" />,
    ///     with the mode of each entry; entries in <see cref="RtDefaultWriteMode.Off" /> are left out.
    /// </summary>
    public IReadOnlyList<(IReadOnlySet<string> Roles, RtDefaultWriteMode Mode)> ActiveReplacementsOf(
        IEnumerable<(string ModelId, string TypeName)> selfAndBase)
    {
        if (_rolesByType.Count == 0)
        {
            return [];
        }

        var entries = new List<(IReadOnlySet<string>, RtDefaultWriteMode)>();
        foreach (var key in selfAndBase)
        {
            if (_rolesByType.TryGetValue(key, out var roles) && TypeRolesModeOf(key) is var mode &&
                mode != RtDefaultWriteMode.Off)
            {
                entries.Add((roles, mode));
            }
        }

        return entries;
    }

    /// <summary>
    ///     The replacement writer sets that apply to a type whose self-and-base chain is <paramref name="selfAndBase" />
    ///     (model id and type name without versions, the type itself first): one set per listed type along the chain.
    ///     A caller must hold a role of <b>every</b> set, so an entry for a derived type can only narrow the set its base
    ///     type has, never widen it.
    /// </summary>
    public IReadOnlyList<IReadOnlySet<string>> ReplacementRolesOf(
        IEnumerable<(string ModelId, string TypeName)> selfAndBase)
    {
        if (_rolesByType.Count == 0)
        {
            return [];
        }

        var sets = new List<IReadOnlySet<string>>();
        foreach (var key in selfAndBase)
        {
            if (_rolesByType.TryGetValue(key, out var roles))
            {
                sets.Add(roles);
            }
        }

        return sets;
    }

    /// <summary>
    ///     Parses a <see cref="RolesByType" /> key <c>Model/Type</c> (or <c>Model_Type</c>, the form an environment
    ///     variable can carry); a model version after <c>@</c> and an element version (<c>DeployableWorkload-1</c>) are
    ///     dropped. False for a key without a model or a type; the policy refuses such a key (fail closed).
    /// </summary>
    public static bool TryParseTypeKey(string? key, out (string ModelId, string TypeName) typeKey)
    {
        typeKey = default;
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        // '/' in configuration files; '_' in environment variables, which may not carry a '/'
        // (DataPermissions__DefaultWriters__RolesByType__System.Communication_DeployableWorkload__0).
        var trimmed = key.Trim();
        var separator = trimmed.Contains('/') ? trimmed.IndexOf('/') : trimmed.LastIndexOf('_');
        if (separator <= 0)
        {
            return false;
        }

        var parts = new[] { trimmed[..separator], trimmed[(separator + 1)..] };

        var model = parts[0].Split('@', 2)[0].Trim();
        var type = parts[1].Trim();
        var dash = type.LastIndexOf('-');
        if (dash > 0 && int.TryParse(type[(dash + 1)..], out _))
        {
            type = type[..dash];
        }

        if (model.Length == 0 || type.Length == 0)
        {
            return false;
        }

        typeKey = (model, type);
        return true;
    }

    private static (string ModelId, string TypeName) ParseTypeKeyOrThrow(string key, string setting) =>
        TryParseTypeKey(key, out var typeKey)
            ? typeKey
            : throw new ArgumentException(
                $"Invalid key '{key}' in DataPermissions:DefaultWriters:{setting}: expected 'Model/Type' (or 'Model_Type' " +
                "in an environment variable). The default writer rule refuses to start with it (fail closed).");

    private static void BoundTokenDecidingTypes(Dictionary<(string, string), IReadOnlySet<string>> rolesByType,
        Dictionary<(string, string), RtDefaultWriteMode> modeByType)
    {
        foreach (var typeKey in TokenDecidingTypes.Select(type => ParseTypeKeyOrThrow(type, "TokenDecidingTypes")))
        {
            var boundedRoles = rolesByType.TryGetValue(typeKey, out var configuredRoles)
                ? configuredRoles.Where(TokenDecidingWriterRoles.Contains)
                : TokenDecidingWriterRoles;
            rolesByType[typeKey] = ToRoleSet(boundedRoles);
            modeByType[typeKey] = RtDefaultWriteMode.Enforce;
        }
    }

    private static IReadOnlySet<string> ToRoleSet(IEnumerable<string>? roles) =>
        new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()),
            StringComparer.Ordinal);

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

    /// <summary>
    ///     Off, AuditOnly (default) or Enforce. Off does not switch off the
    ///     <see cref="RtDefaultWritePolicy.TokenDecidingTypes" /> entries, which are always Enforce.
    /// </summary>
    public RtDefaultWriteMode Mode { get; set; } = RtDefaultWriteMode.AuditOnly;

    /// <summary>The roles every type admits; unset keeps <see cref="RtDefaultWritePolicy.DefaultRoles" />.</summary>
    public string[]? Roles { get; set; }

    /// <summary>
    ///     The roles the types of a CK model admit in addition, by model id without version; unset keeps
    ///     <see cref="RtDefaultWritePolicy.DefaultRolesByModel" />.
    /// </summary>
    public Dictionary<string, string[]>? RolesByModel { get; set; }

    /// <summary>
    ///     Replacement writer sets of single CK types (key <c>Model/Type</c> without versions, e.g.
    ///     <c>System.Communication/DeployableWorkload</c>, in an environment variable
    ///     <c>System.Communication_DeployableWorkload</c>). An entry applies to the type and its derived types; a caller needs a role of every entry along the
    ///     type's base chain. A set map is merged onto <see cref="RtDefaultWritePolicy.DefaultRolesByType" />: an entry
    ///     for a default type (in any key spelling) replaces that default entry, every other entry is added, and a default
    ///     entry is never removed by leaving it out or by a misspelt key (fail closed). A default entry is staged or
    ///     switched off with <see cref="TypeRolesModeByType" />, except the <see cref="RtDefaultWritePolicy.TokenDecidingTypes" />
    ///     entries, which are always Enforce and only narrowed by an entry given here. An entry with an empty list admits
    ///     no non-system writer.
    /// </summary>
    public Dictionary<string, string[]>? RolesByType { get; set; }

    /// <summary>
    ///     Mode of <see cref="RolesByType" />: Off, AuditOnly (default) or Enforce. The
    ///     <see cref="RtDefaultWritePolicy.TokenDecidingTypes" /> entries are always Enforce, whatever this mode.
    /// </summary>
    public RtDefaultWriteMode TypeRolesMode { get; set; } = RtDefaultWriteMode.AuditOnly;

    /// <summary>
    ///     Modes of single <see cref="RolesByType" /> entries (same keys), replacing <see cref="TypeRolesMode" /> for that
    ///     entry only; unset: every entry follows <see cref="TypeRolesMode" />. Ignored for the
    ///     <see cref="RtDefaultWritePolicy.TokenDecidingTypes" /> entries, which are always Enforce.
    /// </summary>
    public Dictionary<string, RtDefaultWriteMode>? TypeRolesModeByType { get; set; }

    /// <summary>The rule these options describe.</summary>
    public RtDefaultWritePolicy ToPolicy()
    {
        var rolesByModel = RolesByModel == null
            ? RtDefaultWritePolicy.DefaultRolesByModel
            : RolesByModel.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)(kv.Value ?? []),
                StringComparer.Ordinal);
        var rolesByType = new Dictionary<string, IReadOnlyList<string>>(RtDefaultWritePolicy.DefaultRolesByType,
            StringComparer.Ordinal);
        foreach (var (key, roles) in RolesByType ?? [])
        {
            // An entry for a default type, in any spelling, replaces the default entry; the policy refuses a key that is
            // not Model/Type, so a misspelt default never coexists silently with its replacement.
            if (RtDefaultWritePolicy.TryParseTypeKey(key, out var typeKey))
            {
                foreach (var defaultKey in rolesByType.Keys.Where(k =>
                             RtDefaultWritePolicy.TryParseTypeKey(k, out var other) && other == typeKey).ToList())
                {
                    rolesByType.Remove(defaultKey);
                }
            }

            rolesByType[key] = roles ?? [];
        }

        return new RtDefaultWritePolicy(Mode, Roles ?? (IEnumerable<string>)RtDefaultWritePolicy.DefaultRoles,
            rolesByModel, rolesByType, TypeRolesMode, TypeRolesModeByType);
    }
}
