using System.Globalization;
using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.SemVer;

namespace Meshmakers.Octo.ConstructionKit.Engine.SemVer;

/// <summary>
///     Default implementation of <see cref="ICkChangelogGenerator" />.
/// </summary>
public class CkChangelogGenerator : ICkChangelogGenerator
{
    private const string DefaultHeader = "# Changelog\n\n";

    /// <inheritdoc />
    public string Generate(string? existingContent, CkVersion version, DateTime date, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note = null,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges = null) =>
        Generate(existingContent, version, date, requiredLevel, classifiedChanges, note, acknowledgedChanges, null);

    /// <inheritdoc />
    public bool HasSection(string? existingContent, CkVersion version)
    {
        var versionToken = version.ToString();
        return ParseSections(existingContent).Sections.Any(s => s.VersionToken == versionToken);
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetUngeneratedLines(string? existingContent, CkVersion version)
    {
        var versionToken = version.ToString();
        var section = ParseSections(existingContent).Sections.FirstOrDefault(s => s.VersionToken == versionToken);
        if (section.Text == null)
        {
            return [];
        }

        // The first line is the "## <version> - <date>" heading; every other non-blank line must have a form the
        // generator writes: a generated group heading, an italic line (note, required bump level) or a change line
        // ("- <change> _(<level> ...)_"). Anything else is collected fragment text or hand-written text.
        return section.Text.Split('\n')
            .Skip(1)
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.Trim().Length > 0 && !IsGeneratedLine(l))
            .ToList();
    }

    private static readonly string[] GeneratedGroupHeadings =
        ["Breaking", "Added", "Changed", "Behavioural changes", "Acknowledged changes"];

    private static bool IsGeneratedLine(string line)
    {
        if (line.StartsWith("### ", StringComparison.Ordinal))
        {
            return GeneratedGroupHeadings.Contains(line.Substring(4).TrimEnd());
        }

        return (line.Length > 1 && line.StartsWith("_", StringComparison.Ordinal) &&
                line.EndsWith("_", StringComparison.Ordinal)) ||
               (line.StartsWith("- ", StringComparison.Ordinal) && line.EndsWith(")_", StringComparison.Ordinal) &&
                line.IndexOf(" _(", StringComparison.Ordinal) > 0);
    }

    /// <inheritdoc />
    public string Generate(string? existingContent, CkVersion version, DateTime date, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges, IReadOnlyList<CkChangelogFragment>? fragments)
    {
        var (header, sections) = ParseSections(existingContent);
        var versionToken = version.ToString();

        var replaceIndex = sections.FindIndex(s => s.VersionToken == versionToken);
        var hasFollowingSection = replaceIndex >= 0 ? replaceIndex < sections.Count - 1 : sections.Count > 0;
        var newSection = BuildSection(version, date, requiredLevel, classifiedChanges, note, hasFollowingSection,
            acknowledgedChanges, fragments);

        var result = new StringBuilder(header);
        if (replaceIndex >= 0)
        {
            // Idempotent update: only the section of the given version is replaced,
            // all other sections stay byte-identical.
            for (var i = 0; i < sections.Count; i++)
            {
                result.Append(i == replaceIndex ? newSection : sections[i].Text);
            }
        }
        else
        {
            // Insert the new section on top — newest first
            result.Append(newSection);
            foreach (var section in sections)
            {
                result.Append(section.Text);
            }
        }

        return result.ToString();
    }

    private static (string Header, List<(string VersionToken, string Text)> Sections) ParseSections(
        string? existingContent)
    {
        if (string.IsNullOrWhiteSpace(existingContent) || existingContent == null)
        {
            return (DefaultHeader, []);
        }

        var sectionStarts = new List<int>();
        var offset = 0;
        while (offset <= existingContent.Length - 3)
        {
            var index = existingContent.IndexOf("## ", offset, StringComparison.Ordinal);
            if (index < 0)
            {
                break;
            }

            // Only accept headings at the start of a line, and not "### " sub-headings
            var isLineStart = index == 0 || existingContent[index - 1] == '\n';
            if (isLineStart)
            {
                sectionStarts.Add(index);
            }

            offset = index + 3;
        }

        if (sectionStarts.Count == 0)
        {
            return (existingContent, []);
        }

        var header = existingContent.Substring(0, sectionStarts[0]);
        var sections = new List<(string VersionToken, string Text)>();
        for (var i = 0; i < sectionStarts.Count; i++)
        {
            var start = sectionStarts[i];
            var end = i < sectionStarts.Count - 1 ? sectionStarts[i + 1] : existingContent.Length;
            var text = existingContent.Substring(start, end - start);
            sections.Add((GetVersionToken(text), text));
        }

        return (header, sections);
    }

    private static string GetVersionToken(string sectionText)
    {
        // Section text starts with "## <version> ..." — the token ends at the first
        // whitespace or line break after the heading marker
        var token = sectionText.Substring(3);
        var endIndex = token.IndexOfAny([' ', '\t', '\r', '\n']);
        return endIndex < 0 ? token : token.Substring(0, endIndex);
    }

    private static string BuildSection(CkVersion version, DateTime date, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note, bool hasFollowingSection,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges, IReadOnlyList<CkChangelogFragment>? fragments)
    {
        var section = new StringBuilder();
        section.Append(
            $"## {version} - {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}\n\n");

        if (note != null)
        {
            section.Append($"_{note}_\n\n");
        }

        if (classifiedChanges.Count > 0)
        {
            section.Append(
                $"_Required bump level: {CkModelChangeFormatter.GetLevelLabel(requiredLevel).ToLowerInvariant()}._\n\n");
        }

        // The entries of the changelog fragments go under the heading of their section - "Added" and
        // "Changed" after the generated lines, the other sections after all generated groups. Without fragments
        // (and without classified changes) nothing below adds output, so the section is byte-identical to before.
        AppendGroup(section, "Breaking", classifiedChanges
            .Where(c => c.Level == CkSemVerLevel.Major));
        AppendGroup(section, "Added", classifiedChanges
                .Where(c => c.Level != CkSemVerLevel.Major && !IsBehavioural(c) &&
                            c.Change.ChangeKind == CkModelChangeKind.Added),
            CkChangelogFragments.RenderSectionEntries(fragments, "Added"));
        AppendGroup(section, "Changed", classifiedChanges
                .Where(c => c.Level != CkSemVerLevel.Major && !IsBehavioural(c) &&
                            c.Change.ChangeKind != CkModelChangeKind.Added),
            CkChangelogFragments.RenderSectionEntries(fragments, "Changed"));

        if (classifiedChanges.Count > 0)
        {
            // AB#6270: behavioural changes and acknowledged exceptions get their own section (breaking ones stay
            // under "Breaking"). Without such changes the section output is unchanged.
            AppendGroup(section, "Behavioural changes", classifiedChanges
                .Where(c => c.Level != CkSemVerLevel.Major && IsBehavioural(c)));
            // AB#6295: changes the author acknowledged, with level and reason. Without any the output is unchanged.
            if (acknowledgedChanges is { Count: > 0 })
            {
                section.Append("### Acknowledged changes\n\n");
                foreach (var acknowledged in acknowledgedChanges)
                {
                    section.Append(
                        $"- {CkModelChangeFormatter.Format(acknowledged.Change.Change)} " +
                        $"_({CkModelChangeFormatter.GetLevelLabel(acknowledged.Change.Level).ToLowerInvariant()} — " +
                        $"acknowledged: {acknowledged.Reason})_\n");
                }

                section.Append('\n');
            }
        }

        foreach (var fragmentSection in CkChangelogFragments.Sections.Where(s => s is not ("Added" or "Changed")))
        {
            AppendGroup(section, fragmentSection, [],
                CkChangelogFragments.RenderSectionEntries(fragments, fragmentSection));
        }

        // Trim the trailing blank line of the last group, then terminate the section
        while (section.Length >= 1 && section[section.Length - 1] == '\n')
        {
            section.Length -= 1;
        }

        section.Append('\n');
        if (hasFollowingSection)
        {
            section.Append('\n');
        }

        return section.ToString();
    }

    private static bool IsBehavioural(CkClassifiedModelChange change) =>
        change.IsBehavioural || change.RequiresAcknowledge;

    private static void AppendGroup(StringBuilder section, string heading,
        IEnumerable<CkClassifiedModelChange> changes, string? fragmentEntries = null)
    {
        var changeList = changes.ToList();
        if (changeList.Count == 0 && fragmentEntries == null)
        {
            return;
        }

        section.Append($"### {heading}\n\n");
        foreach (var change in changeList)
        {
            section.Append(
                $"- {CkModelChangeFormatter.Format(change.Change)} _({CkModelChangeFormatter.GetLevelLabel(change.Level).ToLowerInvariant()} — {change.Reason}" +
                (change.RequiresAcknowledge ? " — requires acknowledge" : "") + ")_\n");
        }

        if (fragmentEntries != null)
        {
            if (changeList.Count > 0)
            {
                section.Append('\n');
            }

            section.Append(fragmentEntries).Append('\n');
        }

        section.Append('\n');
    }
}
