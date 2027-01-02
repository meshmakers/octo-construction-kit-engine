namespace Meshmakers.Octo.ConstructionKit.Engine.Services;

/// <summary>
///     Resolves the script references of <c>migration-meta.yaml</c>. A reference names a file inside the migrations folder;
///     everything else is refused before the file system is asked for the target, by the same rules on every platform.
/// </summary>
internal static class CkMigrationScriptPath
{
    /// <summary>Most references of one meta file that are listed one by one because they cannot be used.</summary>
    internal const int MaxListed = 100;

    /// <summary>Longest reference, in characters.</summary>
    internal const int MaxLength = 1024;

    private const int MaxShownLength = 500;

    private static readonly HashSet<string> DeviceNames = new(
        new[] { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" }
            .Concat("123456789\u00B9\u00B2\u00B3".SelectMany(n => new[] { $"COM{n}", $"LPT{n}" })),
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolves a script reference.</summary>
    /// <param name="migrationsDirectory">The migrations folder</param>
    /// <param name="scriptPath">The reference as written in the meta file; <c>/</c> and <c>\</c> both separate folders</param>
    /// <param name="fullPath">The path of the script below <paramref name="migrationsDirectory" />; the file may be missing. Empty when refused</param>
    /// <returns>False when the reference must not be followed.</returns>
    public static bool TryResolve(string migrationsDirectory, string? scriptPath, out string fullPath)
    {
        fullPath = string.Empty;
        if (scriptPath == null || scriptPath.Length > MaxLength || string.IsNullOrWhiteSpace(scriptPath))
        {
            return false;
        }

        // A rooted path starts with an empty segment or a drive.
        var segments = scriptPath.Split('/', '\\');
        if (!segments.All(IsPlainName))
        {
            return false;
        }

        var current = migrationsDirectory;
        foreach (var segment in segments)
        {
            current = Path.Combine(current, segment);
            if (IsLink(current))
            {
                return false;
            }

            // Nothing below a missing folder exists, so there is no further link to find.
            if (!Directory.Exists(current) && !File.Exists(current))
            {
                break;
            }
        }

        var target = Path.Combine(migrationsDirectory, string.Join(Path.DirectorySeparatorChar.ToString(), segments));

        // The rules above already keep the path inside; this does not depend on them.
        var root = Path.GetFullPath(migrationsDirectory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!Path.GetFullPath(target).StartsWith(root, StringComparison.Ordinal))
        {
            return false;
        }

        fullPath = target;
        return true;
    }

    /// <summary>A path as it may appear in a message: a long one only with its beginning and its length.</summary>
    public static string Shorten(string path)
    {
        if (path.Length <= MaxShownLength)
        {
            return path;
        }

        // Do not cut a surrogate pair.
        var length = char.IsHighSurrogate(path[MaxShownLength - 1]) ? MaxShownLength - 1 : MaxShownLength;
        return $"{path.Substring(0, length)}... ({path.Length} characters)";
    }

    /// <summary>
    ///     A file or folder name without a special meaning: no <c>.</c> or <c>..</c>, no drive or stream (<c>:</c>), no
    ///     trailing dot or space (Windows drops them) and no device name.
    /// </summary>
    private static bool IsPlainName(string segment)
    {
        return segment.Length > 0
               && segment[segment.Length - 1] is not ('.' or ' ')
               && !segment.Any(c => c == ':' || char.IsControl(c))
               && !DeviceNames.Contains(segment.Split('.')[0].TrimEnd(' '));
    }

    /// <summary>A link may lead anywhere, so none is followed, whatever its target is.</summary>
    private static bool IsLink(string path)
    {
#if NETSTANDARD2_0
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
#else
        return new FileInfo(path).LinkTarget != null;
#endif
    }
}
