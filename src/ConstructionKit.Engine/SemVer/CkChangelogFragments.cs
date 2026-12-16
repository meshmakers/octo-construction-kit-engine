using System.Text;
using System.Text.RegularExpressions;

namespace Meshmakers.Octo.ConstructionKit.Engine.SemVer;

/// <summary>
///     One changelog fragment of a repository: a file <c>changelog.d/AB&lt;id&gt;-&lt;slug&gt;.md</c> that carries
///     the change note of one change instead of an edit of the shared <c>CHANGELOG.md</c>.
/// </summary>
/// <param name="Path">The path relative to the repository root, always <c>changelog.d/&lt;name&gt;</c></param>
/// <param name="WorkItemId">The work item id of the file name</param>
/// <param name="Section">The section of the first line (one of <see cref="CkChangelogFragments.Sections" />)</param>
/// <param name="Target">
///     The changelog the entry belongs to, relative to the repository root (a CK model changelog); null for the root
///     <c>CHANGELOG.md</c>
/// </param>
/// <param name="Lines">The entry text, without leading and trailing blank lines and trailing spaces</param>
public sealed record CkChangelogFragment(
    string Path,
    int WorkItemId,
    string Section,
    string? Target,
    IReadOnlyList<string> Lines);

/// <summary>
///     A fragment, the fragment directory or a target changelog is not as the fragment format says. The message names
///     the path and the reason.
/// </summary>
public sealed class CkChangelogFragmentException(string message) : Exception(message);

/// <summary>
///     Reads changelog fragments with the rules of the shared collector of all OctoMesh repositories
///     (octo-pipeline-templates <c>scripts/changelog/collect.py</c>, docs/changelog-fragments.md there): file name,
///     first line <c>### &lt;section&gt;</c>, optional second line <c>target: &lt;path&gt;/CHANGELOG.md</c>, Markdown
///     text without headings. The checks and the order of the entries are those of the collector, so that a CK model
///     changelog written by <c>octo-ckc ValidateVersion --changelog</c> lists the fragments as the collector would.
///     KEEP IN SYNC with collect.py (FRAGMENT_NAME, SECTIONS, parse_fragment, check_changelog_path, read_fragments).
/// </summary>
public static class CkChangelogFragments
{
    /// <summary>The directory of the fragments in the repository root.</summary>
    public const string FragmentDirectory = "changelog.d";

    /// <summary>The file name of every changelog a fragment can target.</summary>
    public const string ChangelogFileName = "CHANGELOG.md";

    /// <summary>The longest fragment text in characters.</summary>
    public const int MaxCharacters = 20000;

    /// <summary>The allowed sections, in the order the collector writes them.</summary>
    public static readonly IReadOnlyList<string> Sections =
        ["Added", "Changed", "Deprecated", "Removed", "Fixed", "Security"];

    private static readonly string SectionList = string.Join("|", Sections);

    private static readonly Regex FragmentNameRegex = new(@"^AB([1-9][0-9]{0,7})-([a-z0-9]+(?:-[a-z0-9]+)*)\.md$", RegexOptions.CultureInvariant);

    private static readonly Regex ControlCharacterRegex = new(@"[\x00-\x08\x0b-\x1f\x7f]", RegexOptions.CultureInvariant);

    private static readonly Regex SectionLineRegex = new(@"^### ([A-Za-z]+)[ \t]*$", RegexOptions.CultureInvariant);

    private static readonly Regex CategoryLineRegex = new(@"^\s*category\s*:", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex TargetLineRegex = new(@"^target:[ \t]*(\S.*?)[ \t]*$", RegexOptions.CultureInvariant);

    private static readonly Regex HeadingRegex = new(@"^\s{0,3}#{1,6}(?:[ \t]|$)", RegexOptions.CultureInvariant);

    private static readonly Regex HtmlHeadingRegex = new(@"<\s*/?\s*h[1-6]\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex UnderlineRegex = new(@"^\s{0,3}(?:=+|-+)\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex FenceRegex = new(@"^\s{0,3}(?:`{3,}|~{3,})", RegexOptions.CultureInvariant);

    private static readonly Regex AnyTargetLineRegex = new(@"^\s*target\s*:", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex TrailingBlanksRegex = new(@"[ \t]+$", RegexOptions.CultureInvariant);

    private static readonly Regex DriveRegex = new(@"^[A-Za-z]:", RegexOptions.CultureInvariant);

    /// <summary>
    ///     Parses the text of one fragment into section, target and entry lines. Throws
    ///     <see cref="CkChangelogFragmentException" /> with the reason (without the path) when the text breaks a rule.
    /// </summary>
    /// <param name="text">The fragment text</param>
    /// <returns>Section, target (null: the root changelog) and the entry lines</returns>
    public static (string Section, string? Target, IReadOnlyList<string> Lines) Parse(string text)
    {
        if (text.Length > MaxCharacters)
        {
            throw new CkChangelogFragmentException($"is longer than {MaxCharacters} characters");
        }

        if (ControlCharacterRegex.IsMatch(text))
        {
            throw new CkChangelogFragmentException("holds a carriage return or another control character");
        }

        var lines = text.Split('\n');
        var head = SectionLineRegex.Match(lines[0]);
        if (!head.Success)
        {
            if (CategoryLineRegex.IsMatch(lines[0]))
            {
                throw new CkChangelogFragmentException(
                    $"uses 'category:'; the first line is '### <{SectionList}>' (octo-claude-pm form)");
            }

            if (string.IsNullOrWhiteSpace(lines[0]))
            {
                throw new CkChangelogFragmentException(
                    $"has no section line; the first line is '### <{SectionList}>'");
            }

            throw new CkChangelogFragmentException($"does not start with a section line '### <{SectionList}>'");
        }

        var section = head.Groups[1].Value;
        if (!Sections.Contains(section, StringComparer.Ordinal))
        {
            throw new CkChangelogFragmentException(
                $"names the unknown section '{section}' (allowed: {string.Join(", ", Sections)})");
        }

        var body = lines.Skip(1).ToList();
        string? target = null;
        if (body.Count > 0 && body[0].StartsWith("target:", StringComparison.Ordinal))
        {
            var match = TargetLineRegex.Match(body[0]);
            if (!match.Success)
            {
                throw new CkChangelogFragmentException("has an empty target line");
            }

            target = match.Groups[1].Value;
            if (target == ChangelogFileName)
            {
                target = null; // the root changelog is the default
            }

            body.RemoveAt(0);
        }

        while (body.Count > 0 && string.IsNullOrWhiteSpace(body[0]))
        {
            body.RemoveAt(0);
        }

        while (body.Count > 0 && string.IsNullOrWhiteSpace(body[body.Count - 1]))
        {
            body.RemoveAt(body.Count - 1);
        }

        if (body.Count == 0)
        {
            throw new CkChangelogFragmentException("has no entry text after its section line");
        }

        foreach (var line in body)
        {
            if (HeadingRegex.IsMatch(line) || HtmlHeadingRegex.IsMatch(line))
            {
                throw new CkChangelogFragmentException("holds a heading");
            }

            if (UnderlineRegex.IsMatch(line))
            {
                throw new CkChangelogFragmentException("holds a heading underline or rule");
            }

            if (FenceRegex.IsMatch(line))
            {
                throw new CkChangelogFragmentException("holds a code fence");
            }

            if (line.IndexOf("<!--", StringComparison.Ordinal) >= 0)
            {
                throw new CkChangelogFragmentException("holds an HTML comment");
            }

            if (AnyTargetLineRegex.IsMatch(line))
            {
                throw new CkChangelogFragmentException(
                    "holds a 'target:' line that is not the line right after the section line");
            }
        }

        return (section, target, body.Select(l => TrailingBlanksRegex.Replace(l, "")).ToList());
    }

    /// <summary>
    ///     The absolute path of a changelog inside <paramref name="repositoryRoot" />. Refuses an absolute path,
    ///     '..', '.', an empty part, a backslash, a name other than CHANGELOG.md, a symlink on the way, a missing or
    ///     irregular file and anything outside the repository.
    /// </summary>
    /// <param name="repositoryRoot">The repository root</param>
    /// <param name="relativePath">The path relative to the root, with '/'</param>
    /// <param name="what">How the message names the path, e.g. "its target"</param>
    /// <returns>The absolute path of the changelog</returns>
    public static string CheckChangelogPath(string repositoryRoot, string relativePath, string what)
    {
        if (string.IsNullOrEmpty(relativePath) || relativePath.StartsWith("/", StringComparison.Ordinal) || relativePath.IndexOf('\\') >= 0 ||
            DriveRegex.IsMatch(relativePath))
        {
            throw new CkChangelogFragmentException($"{what} '{relativePath}' is no relative path inside the repository");
        }

        var parts = relativePath.Split('/');
        if (parts.Any(p => p is "" or "." or ".."))
        {
            throw new CkChangelogFragmentException(
                $"{what} '{relativePath}' leaves the repository or is not normalised (no '.', '..' or '//')");
        }

        if (parts[parts.Length - 1] != ChangelogFileName)
        {
            throw new CkChangelogFragmentException($"{what} '{relativePath}' is no {ChangelogFileName}");
        }

        var root = Path.GetFullPath(repositoryRoot);
        var current = root;
        string? throughFile = null;
        foreach (var part in parts)
        {
            if (throughFile == null && File.Exists(current) && current != root)
            {
                throughFile = current;
            }

            current = Path.Combine(current, part);
            if (IsSymbolicLink(current))
            {
                throw new CkChangelogFragmentException(
                    $"{what} '{relativePath}' goes through a symlink ({ToTarget(root, current)})");
            }
        }

        if (throughFile != null)
        {
            // e.g. 'CHANGELOG.md/CHANGELOG.md': a path that runs through a file
            throw new CkChangelogFragmentException($"{what} '{relativePath}' cannot be read as a file");
        }

        if (Directory.Exists(current))
        {
            throw new CkChangelogFragmentException($"{what} '{relativePath}' is no regular file");
        }

        if (!File.Exists(current))
        {
            throw new CkChangelogFragmentException($"{what} '{relativePath}' does not exist");
        }

        return current;
    }

    /// <summary>
    ///     Every fragment of the work tree, sorted by path (ordinal). Anything in <c>changelog.d/</c> (in any case) that
    ///     is no valid fragment throws: a release never leaves an entry behind silently. No directory: no fragments.
    /// </summary>
    /// <param name="repositoryRoot">The repository root</param>
    /// <returns>The fragments, sorted by path</returns>
    public static IReadOnlyList<CkChangelogFragment> ReadAll(string repositoryRoot)
    {
        var root = Path.GetFullPath(repositoryRoot);
        if (!Directory.Exists(root))
        {
            throw new CkChangelogFragmentException($"{repositoryRoot} is no directory");
        }

        var entries = Directory.EnumerateFileSystemEntries(root)
            .Select(Path.GetFileName)
            .Where(n => string.Equals(n, FragmentDirectory, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var entry in entries)
        {
            if (entry != FragmentDirectory)
            {
                throw new CkChangelogFragmentException($"{entry}/ must be spelled {FragmentDirectory}/");
            }
        }

        if (entries.Count == 0)
        {
            return [];
        }

        var directory = new DirectoryInfo(Path.Combine(root, FragmentDirectory));
        if (IsSymbolicLink(directory.FullName) || !directory.Exists)
        {
            throw new CkChangelogFragmentException($"{FragmentDirectory} is no plain directory (symlink or file)");
        }

        var found = new List<CkChangelogFragment>();
        foreach (var info in directory.EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var relative = $"{FragmentDirectory}/{info.Name}";
            if (IsSymbolicLink(info.FullName))
            {
                throw new CkChangelogFragmentException($"{relative} is a symlink; a fragment is a regular file");
            }

            if (info is DirectoryInfo)
            {
                throw new CkChangelogFragmentException(
                    $"{relative}/ is a nested directory; fragments lie directly in {FragmentDirectory}/");
            }

            if ((info.Attributes & FileAttributes.Device) != 0)
            {
                throw new CkChangelogFragmentException($"{relative} is no regular file");
            }

            var name = FragmentNameRegex.Match(info.Name);
            if (!name.Success)
            {
                throw new CkChangelogFragmentException(
                    $"{relative} is no fragment name ({FragmentDirectory}/AB<id>-<slug>.md, slug in lower case a-z0-9 and '-')");
            }

            try
            {
                var (section, target, lines) = Parse(ReadText(info.FullName, relative));
                if (target != null)
                {
                    CheckChangelogPath(root, target, "its target");
                }

                found.Add(new CkChangelogFragment(relative, int.Parse(name.Groups[1].Value,
                    System.Globalization.CultureInfo.InvariantCulture), section, target, lines));
            }
            catch (CkChangelogFragmentException e) when (!e.Message.StartsWith(relative, StringComparison.Ordinal))
            {
                throw new CkChangelogFragmentException($"{relative} {e.Message}");
            }
        }

        return found;
    }

    /// <summary>
    ///     The repository root of <paramref name="startDirectory" />: the nearest directory, the start included, that
    ///     holds a <c>.git</c> entry (a directory, or a file in a worktree). Null when there is none.
    /// </summary>
    /// <param name="startDirectory">A directory inside the repository, e.g. the model directory</param>
    /// <returns>The repository root, or null</returns>
    public static string? FindRepositoryRoot(string startDirectory)
    {
        var current = new DirectoryInfo(Path.GetFullPath(startDirectory));
        while (current != null)
        {
            var git = Path.Combine(current.FullName, ".git");
            if (Directory.Exists(git) || File.Exists(git))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        return null;
    }

    /// <summary>
    ///     The path of <paramref name="absoluteChangelogPath" /> relative to <paramref name="repositoryRoot" />, with
    ///     '/', as a fragment names it in its <c>target:</c> line.
    /// </summary>
    /// <param name="repositoryRoot">The repository root</param>
    /// <param name="absoluteChangelogPath">The changelog path</param>
    /// <returns>The relative path with '/'</returns>
    public static string ToTarget(string repositoryRoot, string absoluteChangelogPath)
    {
        var root = Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(absoluteChangelogPath);
        if (!path.StartsWith(root, StringComparison.Ordinal))
        {
            throw new CkChangelogFragmentException($"'{absoluteChangelogPath}' lies outside the repository '{repositoryRoot}'");
        }

        return path.Substring(root.Length).Replace(Path.DirectorySeparatorChar, '/');
    }

    /// <summary>
    ///     The entries of one section as the collector writes them: the fragments of the section ordered by work item
    ///     id, then path (ordinal); the lines of one fragment joined by '\n', a blank line between two fragments. Null
    ///     when no fragment has the section.
    /// </summary>
    /// <param name="fragments">The fragments of one changelog</param>
    /// <param name="section">The section</param>
    /// <returns>The entry text without a trailing line break, or null</returns>
    public static string? RenderSectionEntries(IReadOnlyList<CkChangelogFragment>? fragments, string section)
    {
        if (fragments == null)
        {
            return null;
        }

        var ofSection = fragments.Where(f => f.Section == section)
            .OrderBy(f => f.WorkItemId)
            .ThenBy(f => f.Path, StringComparer.Ordinal)
            .ToList();
        if (ofSection.Count == 0)
        {
            return null;
        }

        var text = new StringBuilder();
        for (var i = 0; i < ofSection.Count; i++)
        {
            if (i > 0)
            {
                text.Append("\n\n");
            }

            text.Append(string.Join("\n", ofSection[i].Lines));
        }

        return text.ToString();
    }

    private static bool IsSymbolicLink(string path)
    {
        var file = new FileInfo(path);
        var directory = new DirectoryInfo(path);
        // Attributes of a path that does not exist are -1 (every flag); only an existing entry is checked
        return (file.Exists || directory.Exists) &&
               ((file.Exists ? file.Attributes : directory.Attributes) & FileAttributes.ReparsePoint) != 0;
    }

    private static string ReadText(string path, string relative)
    {
        var bytes = File.ReadAllBytes(path);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new CkChangelogFragmentException($"{relative} is not UTF-8");
        }
    }
}
