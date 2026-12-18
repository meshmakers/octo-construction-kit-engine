namespace Meshmakers.Octo.Runtime.Contracts.DataPermissions;

/// <summary>
///     How the default reader rule treats a read of a type that no enforced data policy governs.
/// </summary>
public enum RtDefaultReadMode
{
    /// <summary>The rule is not evaluated; such a read returns every row as before.</summary>
    Off,

    /// <summary>
    ///     A read that <see cref="Enforce" /> would filter returns every row, and the would-deny read is logged and
    ///     published as an audit event, aggregated per tenant, principal, type and window (subject, principal kind, roles,
    ///     type and path, never a token).
    /// </summary>
    AuditOnly,

    /// <summary>Rows of a type the caller holds no role of the type's reader set for are filtered out (0 rows).</summary>
    Enforce
}

/// <summary>
///     The default reader rule (AB#10501, same shape as the default writer rule <see cref="RtDefaultWritePolicy" />): a
///     non-system principal reads entities of a type that no enforced data policy governs only when it holds a role of
///     the type's reader set, or a role an AuditOnly data policy grants Read on the type. The reader set is
///     <see cref="Roles" /> plus the roles of the CK models of the type and its base types in <see cref="RolesByModel" />.
///     A model in <see cref="ReplacementRolesByModel" /> (by default System.Identity) replaces that set for its types and
///     every type derived from them: only a role of the replacement set reads them, whatever the broad set, the model
///     roles or an AuditOnly grant. <see cref="RolesByType" /> admits further roles for exactly one type each (not its
///     derived types, and not where a replacement set applies), for service accounts whose whole job is one or two
///     types (AB#11295). Types with an enforced data policy keep their policy; system sessions are never judged.
/// </summary>
public sealed class RtDefaultReadPolicy
{
    /// <summary>The roles every type admits by default.</summary>
    public static readonly IReadOnlyList<string> DefaultRoles =
        ["TenantManagement", "Development", "DataModelManagement", "CommunicationManagement", "TenantReader"];

    /// <summary>The roles the types of one CK model admit in addition, by default.</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultRolesByModel =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["System.UI"] = ["DashboardManagement", "DashboardViewer"],
            ["System.Bot"] = ["BotManagement"],
            ["System.Reporting"] = ["ReportingManagement", "ReportingViewer"]
        };

    /// <summary>
    ///     The replacement reader sets of CK models, by default: the System.Identity types (users, roles, clients, data
    ///     policies) are read only by <c>UserManagement</c> or <c>TenantManagement</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultReplacementRolesByModel =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["System.Identity"] = ["UserManagement", "TenantManagement"]
        };

    /// <summary>
    ///     The roles single types admit in addition, by default (AB#11295): the knowledge lint service account of
    ///     System.Ai.Knowledge (role <c>KnowledgeLinter</c>) reads the knowledge pages it checks and no other type.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> DefaultRolesByType =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            ["System.Ai/KnowledgePage"] = ["KnowledgeLinter"],
            ["System.Ai/KnowledgePageVersion"] = ["KnowledgeLinter"]
        };

    /// <summary>The rule with the default roles in <see cref="RtDefaultReadMode.AuditOnly" />.</summary>
    public static readonly RtDefaultReadPolicy Default = new(RtDefaultReadMode.AuditOnly, DefaultRoles,
        DefaultRolesByModel, DefaultReplacementRolesByModel, DefaultRolesByType);

    /// <summary>The rule switched off.</summary>
    public static readonly RtDefaultReadPolicy Off = new(RtDefaultReadMode.Off, DefaultRoles, DefaultRolesByModel,
        DefaultReplacementRolesByModel, DefaultRolesByType);

    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _rolesByModel;
    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _replacementRolesByModel;
    private readonly IReadOnlyDictionary<string, IReadOnlySet<string>> _rolesByType;

    /// <summary>Creates a rule.</summary>
    /// <param name="mode">Off, AuditOnly or Enforce; an undefined value is taken as Enforce (fail closed)</param>
    /// <param name="roles">The roles every type admits</param>
    /// <param name="rolesByModel">The roles the types of a CK model (key: model id without version) admit in addition</param>
    /// <param name="replacementRolesByModel">
    ///     Replacement reader sets of CK models (key: model id without version): the types of the model and every type
    ///     derived from them are read only with a role of the set; none when null
    /// </param>
    /// <param name="rolesByType">
    ///     The roles single types (key: <c>&lt;model&gt;/&lt;type&gt;</c> without version) admit in addition, for exactly
    ///     that type; none when null
    /// </param>
    public RtDefaultReadPolicy(RtDefaultReadMode mode, IEnumerable<string> roles,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByModel = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? replacementRolesByModel = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByType = null)
    {
        if (Enum.IsDefined(mode))
        {
            Mode = mode;
            UndefinedModeSettings = [];
        }
        else
        {
            Mode = RtDefaultReadMode.Enforce;
            UndefinedModeSettings = ["Mode"];
        }

        Roles = ToRoleSet(roles);
        _rolesByModel = ToModelMap(rolesByModel);
        _replacementRolesByModel = ToModelMap(replacementRolesByModel);
        _rolesByType = ToTypeMap(rolesByType);
    }

    /// <summary>The mode.</summary>
    public RtDefaultReadMode Mode { get; }

    /// <summary>
    ///     The settings (names only, no values) whose mode was not Off, AuditOnly or Enforce; each was taken as Enforce
    ///     (fail closed). The host logs them at start.
    /// </summary>
    public IReadOnlyList<string> UndefinedModeSettings { get; }

    /// <summary>The roles every type admits.</summary>
    public IReadOnlySet<string> Roles { get; }

    /// <summary>The roles the types of a CK model admit in addition, by model id without version.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> RolesByModel => _rolesByModel;

    /// <summary>The replacement reader sets, by model id without version.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> ReplacementRolesByModel => _replacementRolesByModel;

    /// <summary>
    ///     The roles single types admit in addition, by type id <c>&lt;model&gt;/&lt;type&gt;</c> without version: for
    ///     exactly that type, not its derived types, and not where a replacement set applies.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> RolesByType => _rolesByType;

    /// <summary>
    ///     True when a role of <paramref name="callerRoles" /> is in the <see cref="RolesByType" /> entry of exactly
    ///     <paramref name="ckTypeId" /> (<c>&lt;model&gt;/&lt;type&gt;</c>; versions are ignored, as in
    ///     <see cref="RtDefaultWritePolicy.TryParseTypeKey" />). A replacement set along the type's chain still decides
    ///     alone; the filter factory checks it first.
    /// </summary>
    /// <param name="ckTypeId">The type the row is stored as, e.g. <c>System.Ai/KnowledgePage</c></param>
    /// <param name="callerRoles">The role names of the caller</param>
    public bool AdmitsType(string ckTypeId, IEnumerable<string> callerRoles) =>
        _rolesByType.Count > 0 && TypeKey(ckTypeId) is { } key && _rolesByType.TryGetValue(key, out var typeRoles) &&
        callerRoles.Any(typeRoles.Contains);

    /// <summary>True when a role of <paramref name="callerRoles" /> is in <see cref="Roles" />.</summary>
    public bool AdmitsBroadly(IEnumerable<string> callerRoles) => callerRoles.Any(Roles.Contains);

    /// <summary>
    ///     The replacement reader sets that apply to a type whose own CK model and the models of its base types are
    ///     <paramref name="ckModelIds" />: one set per listed model along the chain. A caller needs a role of every set.
    /// </summary>
    public IReadOnlyList<IReadOnlySet<string>> ReplacementSetsOf(IEnumerable<string> ckModelIds)
    {
        if (_replacementRolesByModel.Count == 0)
        {
            return [];
        }

        var sets = new List<IReadOnlySet<string>>();
        foreach (var ckModelId in ckModelIds.Distinct(StringComparer.Ordinal))
        {
            if (_replacementRolesByModel.TryGetValue(ckModelId, out var set))
            {
                sets.Add(set);
            }
        }

        return sets;
    }

    /// <summary>
    ///     True when a role of <paramref name="callerRoles" /> is in the reader set of a type whose own CK model and the
    ///     models of its base types are <paramref name="ckModelIds" />: with a replacement set along the chain, a role of
    ///     every replacement set; otherwise a role of <see cref="Roles" /> or of the roles of one of the models. An
    ///     AuditOnly data policy grant is judged by the caller (it does not widen a replacement set).
    /// </summary>
    /// <param name="ckModelIds">CK model ids without version, e.g. <c>System.UI</c></param>
    /// <param name="callerRoles">The role names of the caller</param>
    public bool Admits(IEnumerable<string> ckModelIds, IEnumerable<string> callerRoles)
    {
        var models = ckModelIds as IReadOnlyCollection<string> ?? ckModelIds.ToList();
        var roles = callerRoles as IReadOnlyCollection<string> ?? callerRoles.ToList();
        var replacements = ReplacementSetsOf(models);
        if (replacements.Count > 0)
        {
            return replacements.All(set => roles.Any(set.Contains));
        }

        if (roles.Any(Roles.Contains))
        {
            return true;
        }

        foreach (var ckModelId in models)
        {
            if (_rolesByModel.TryGetValue(ckModelId, out var modelRoles) && roles.Any(modelRoles.Contains))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     The reader set of a type whose own CK model and the models of its base types are <paramref name="ckModelIds" />,
    ///     sorted (for messages and logs): the intersection of the replacement sets when one applies, else the broad set
    ///     plus the model roles.
    /// </summary>
    public IReadOnlyList<string> ReaderRolesOf(IEnumerable<string> ckModelIds)
    {
        var models = ckModelIds as IReadOnlyCollection<string> ?? ckModelIds.ToList();
        var replacements = ReplacementSetsOf(models);
        if (replacements.Count > 0)
        {
            var intersection = new SortedSet<string>(replacements[0], StringComparer.Ordinal);
            foreach (var set in replacements.Skip(1))
            {
                intersection.IntersectWith(set);
            }

            return intersection.ToList();
        }

        var roles = new SortedSet<string>(Roles, StringComparer.Ordinal);
        foreach (var ckModelId in models)
        {
            if (_rolesByModel.TryGetValue(ckModelId, out var modelRoles))
            {
                roles.UnionWith(modelRoles);
            }
        }

        return roles.ToList();
    }

    private static IReadOnlySet<string> ToRoleSet(IEnumerable<string>? roles) =>
        new HashSet<string>((roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim()),
            StringComparer.Ordinal);

    /// <summary>
    ///     The type key <c>&lt;model&gt;/&lt;type&gt;</c> of a type id or a configuration key (<c>Model/Type</c>, or
    ///     <c>Model_Type</c> in an environment variable; versions dropped), parsed as the default writer rule parses its
    ///     <c>RolesByType</c> keys; null when the id names no model or no type.
    /// </summary>
    internal static string? TypeKey(string? ckTypeId) =>
        RtDefaultWritePolicy.TryParseTypeKey(ckTypeId, out var key) ? key.ModelId + "/" + key.TypeName : null;

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ToTypeMap(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? map)
    {
        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var (key, roles) in map ?? new Dictionary<string, IReadOnlyList<string>>())
        {
            // Same key grammar as the default writer rule; a key that is not Model/Type throws when the rule is built
            // (fail closed: every read fails), so a typo never looks like a configured admission.
            var typeKey = TypeKey(key) ?? throw new ArgumentException(
                $"Invalid key '{key}' in DataPermissions:DefaultReaders:RolesByType: expected 'Model/Type' (or " +
                "'Model_Type' in an environment variable).");
            result[typeKey] = ToRoleSet(roles);
        }

        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<string>> ToModelMap(
        IReadOnlyDictionary<string, IReadOnlyList<string>>? map) =>
        (map ?? new Dictionary<string, IReadOnlyList<string>>())
        .Where(kv => !string.IsNullOrWhiteSpace(kv.Key))
        .ToDictionary(kv => kv.Key.Split('@', 2)[0].Trim(), kv => ToRoleSet(kv.Value), StringComparer.Ordinal);
}

/// <summary>
///     Configuration of the default reader rule (<see cref="RtDefaultReadPolicy" />), section <see cref="SectionName" />.
///     A host sets the mode per cluster, e.g. with the environment variable
///     <c>DataPermissions__DefaultReaders__Mode=Enforce</c>. A list left unset keeps its default; a list that is set
///     replaces the default, except <see cref="ReplacementRolesByModel" /> and <see cref="RolesByType" />, which are merged
///     onto their defaults (an entry is never removed by leaving it out).
/// </summary>
public sealed class RtDefaultReadOptions
{
    /// <summary>The configuration section.</summary>
    public const string SectionName = "DataPermissions:DefaultReaders";

    /// <summary>Off, AuditOnly (default) or Enforce.</summary>
    public RtDefaultReadMode Mode { get; set; } = RtDefaultReadMode.AuditOnly;

    /// <summary>The roles every type admits; unset keeps <see cref="RtDefaultReadPolicy.DefaultRoles" />.</summary>
    public string[]? Roles { get; set; }

    /// <summary>
    ///     The roles the types of a CK model admit in addition, by model id without version; unset keeps
    ///     <see cref="RtDefaultReadPolicy.DefaultRolesByModel" />.
    /// </summary>
    public Dictionary<string, string[]>? RolesByModel { get; set; }

    /// <summary>
    ///     Replacement reader sets by model id without version, merged onto
    ///     <see cref="RtDefaultReadPolicy.DefaultReplacementRolesByModel" />: an entry for a default model replaces that
    ///     entry, every other entry is added. An entry with an empty list admits no non-system reader.
    /// </summary>
    public Dictionary<string, string[]>? ReplacementRolesByModel { get; set; }

    /// <summary>
    ///     Roles single types admit in addition, by type id <c>&lt;model&gt;/&lt;type&gt;</c> without version, merged onto
    ///     <see cref="RtDefaultReadPolicy.DefaultRolesByType" />: an entry for a default type replaces that entry, every
    ///     other entry is added; an entry with an empty list admits no further role for that type.
    /// </summary>
    public Dictionary<string, string[]>? RolesByType { get; set; }

    /// <summary>The rule these options describe.</summary>
    public RtDefaultReadPolicy ToPolicy()
    {
        var rolesByModel = RolesByModel == null
            ? RtDefaultReadPolicy.DefaultRolesByModel
            : RolesByModel.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)(kv.Value ?? []),
                StringComparer.Ordinal);
        var replacements = new Dictionary<string, IReadOnlyList<string>>(
            RtDefaultReadPolicy.DefaultReplacementRolesByModel, StringComparer.Ordinal);
        foreach (var (model, roles) in ReplacementRolesByModel ?? [])
        {
            replacements[model.Split('@', 2)[0].Trim()] = roles ?? [];
        }

        var rolesByType = new Dictionary<string, IReadOnlyList<string>>(
            RtDefaultReadPolicy.DefaultRolesByType, StringComparer.Ordinal);
        foreach (var (type, roles) in RolesByType ?? [])
        {
            // An entry for a default type, in any spelling, replaces the default entry; an invalid key is refused by
            // the policy.
            rolesByType[RtDefaultReadPolicy.TypeKey(type) ?? type] = roles ?? [];
        }

        return new RtDefaultReadPolicy(Mode, Roles ?? (IEnumerable<string>)RtDefaultReadPolicy.DefaultRoles,
            rolesByModel, replacements, rolesByType);
    }
}
