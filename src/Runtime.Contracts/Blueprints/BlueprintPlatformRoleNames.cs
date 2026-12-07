namespace Meshmakers.Octo.Runtime.Contracts.Blueprints;

/// <summary>
///     The built-in roles of the platform (the identity service's bootstrap seed) plus the administrator role. A blueprint
///     can never hand one of them out through a seed entity, whatever entity carries the name: the asset repository's
///     seed guard refuses such a seed at install, and the communication controller refuses the role again before it
///     materialises a pipeline role grant. Both use this one list, so a name one side knows the other cannot overlook.
/// </summary>
/// <remarks>
///     Kept in sync with the bootstrap seed of the identity service (<c>System.Identity.Bootstrap</c>). Comparison ignores
///     case and surrounding white space, the way identity compares normalized role names.
/// </remarks>
public static class BlueprintPlatformRoleNames
{
    /// <summary>Every platform role name.</summary>
    public static IReadOnlySet<string> All { get; } = new HashSet<string>(
    [
        "TenantAdmin", "TenantManagement", "UserManagement", "CommunicationManagement", "Development",
        "AdminPanelManagement", "BotManagement", "DashboardManagement", "DashboardViewer", "ReportingManagement",
        "ReportingViewer", "DataModelManagement", "StreamDataAdmin", "StreamDataWriter", "StreamDataReader",
        "SecretManagement", "FileManagement", "FileViewer", "AiBudgetAdmin", "ClientProvisioning",
        "WorkloadDeployment", "BlueprintManagement"
    ], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     Whether <paramref name="name" /> is a platform role name (ignoring case and surrounding white space). A blank
    ///     name is not.
    /// </summary>
    public static bool Contains(string? name) =>
        !string.IsNullOrWhiteSpace(name) && All.Contains(name.Trim());
}
