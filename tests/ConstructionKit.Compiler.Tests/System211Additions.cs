namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>
///     The System 2.11.0 additions: a <c>writeAccess</c> block on the five platform registry types and the
///     acknowledgements in <c>ckModel.yaml</c>. Tests that rebuild an older System from the real sources cut them off
///     with <see cref="Remove" />, so the older versions compile as they were published.
/// </summary>
internal static class System211Additions
{
    /// <summary>The channel of the registry blocks; no service opens a session on it.</summary>
    internal const string Channel = "System/PlatformRegistry";

    /// <summary>The types that declare the block.</summary>
    internal static readonly string[] RestrictedTypes =
        ["Tenant", "BlueprintInstallation", "BlueprintHistory", "BlueprintBackup", "MigrationHistory"];

    /// <summary>The platform-managed types that stay writable because users edit them.</summary>
    internal static readonly string[] WritableTypes =
        ["Configuration", "TenantConfiguration", "TenantModeConfiguration", "AutoIncrement"];

    private const string Block =
        "    # System 2.11.0: only system sessions write this type (no service sets the channel).\n" +
        "    writeAccess:\n" +
        "      channels:\n" +
        "        - " + Channel + "\n";

    /// <summary>Removes the 2.11.0 additions from one source file (relative path with forward slashes).</summary>
    internal static string Remove(string path, string yaml) =>
        path == "ckModel.yaml" ? RemoveAcknowledgements(yaml) : yaml.Replace(Block, "", StringComparison.Ordinal);

    /// <summary>
    ///     Removes the <c>compatibility</c> block of <c>ckModel.yaml</c>. Its acknowledgements are valid only against
    ///     2.10.0; a test that publishes the current sources as a first release, or compares a later version with
    ///     them, keeps the blocks and drops the acknowledgements.
    /// </summary>
    internal static string RemoveAcknowledgements(string yaml)
    {
        var start = yaml.IndexOf("compatibility:\n", StringComparison.Ordinal);
        if (start < 0)
        {
            return yaml;
        }

        var end = yaml.IndexOf("description:", start, StringComparison.Ordinal);
        return yaml[..start] + yaml[end..];
    }

    /// <summary>The number of blocks in one source file.</summary>
    internal static int CountBlocks(string yaml)
    {
        var count = 0;
        for (var index = yaml.IndexOf(Block, StringComparison.Ordinal);
             index >= 0;
             index = yaml.IndexOf(Block, index + Block.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }
}
