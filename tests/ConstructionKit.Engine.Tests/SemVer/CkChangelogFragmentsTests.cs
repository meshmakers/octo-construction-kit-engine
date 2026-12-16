using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.SemVer;
using Meshmakers.Octo.ConstructionKit.Engine.SemVer;
using Newtonsoft.Json.Linq;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.SemVer;

/// <summary>
///     Changelog fragments in CK model changelogs: the reader follows the rules of the shared changelog collector, the
///     generator writes the fragment entries in the collector's order (parity with recorded collector output), and
///     without fragments the generator output is unchanged.
/// </summary>
public sealed class CkChangelogFragmentsTests : IDisposable
{
    private static readonly DateTime Date = new(2026, 7, 17, 12, 0, 0, DateTimeKind.Utc);

    private readonly CkChangelogGenerator _generator = new();
    private readonly string _root;

    public CkChangelogFragmentsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"CkChangelogFragments_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
        Write("CHANGELOG.md", "# Changelog\n");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private void Write(string relativePath, string text)
    {
        var path = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Fragment(string name, string text) => Write($"changelog.d/{name}", text);

    private string Refused() =>
        Assert.Throws<CkChangelogFragmentException>(() => CkChangelogFragments.ReadAll(_root)).Message;

    private static CkClassifiedModelChange Change(CkSemVerLevel level, CkModelChangeKind changeKind,
        CkModelElementKind elementKind, string elementId, string reason, string? property = null)
    {
        return new CkClassifiedModelChange
        {
            Change = new CkModelChange
            {
                ChangeKind = changeKind, ElementKind = elementKind, ElementId = elementId, Property = property,
                OldValue = changeKind == CkModelChangeKind.Modified ? "a" : null,
                NewValue = changeKind == CkModelChangeKind.Modified ? "b" : null
            },
            Level = level,
            Reason = reason
        };
    }

    private static readonly IReadOnlyList<CkClassifiedModelChange> SampleChanges =
    [
        Change(CkSemVerLevel.Major, CkModelChangeKind.Removed, CkModelElementKind.Attribute, "Old-1",
            "consumers reference the removed element"),
        Change(CkSemVerLevel.Minor, CkModelChangeKind.Added, CkModelElementKind.EnumValue, "State-1/Standby",
            "purely additive enum value"),
        Change(CkSemVerLevel.Patch, CkModelChangeKind.Modified, CkModelElementKind.Type, "Machine-1",
            "purely documentational change", "description")
    ];

    // ------------------------------------------------------------------ reader: the collector's rules

    [Fact]
    public void ReadAll_WithoutDirectory_ReturnsNothing()
    {
        Assert.Empty(CkChangelogFragments.ReadAll(_root));
    }

    [Fact]
    public void ReadAll_ParsesSectionTargetAndText_SortedByPath()
    {
        Write("src/Model/ConstructionKit/CHANGELOG.md", "# Changelog\n");
        Fragment("AB20-b.md", "### Fixed\n\nfix b  \n\n");
        Fragment("AB3-a.md", "### Added\ntarget: src/Model/ConstructionKit/CHANGELOG.md\n- add a\n  more\n");
        Fragment("AB4-root.md", "### Changed\ntarget: CHANGELOG.md\nroot\n");

        var fragments = CkChangelogFragments.ReadAll(_root);

        Assert.Equal(["changelog.d/AB20-b.md", "changelog.d/AB3-a.md", "changelog.d/AB4-root.md"],
            fragments.Select(f => f.Path));
        Assert.Equal((20, "Fixed", (string?)null), (fragments[0].WorkItemId, fragments[0].Section, fragments[0].Target));
        Assert.Equal(["fix b"], fragments[0].Lines);
        Assert.Equal("src/Model/ConstructionKit/CHANGELOG.md", fragments[1].Target);
        Assert.Equal(["- add a", "  more"], fragments[1].Lines);
        Assert.Null(fragments[2].Target); // the root changelog is the default
    }

    [Theory]
    [InlineData("AB0-x.md")]
    [InlineData("AB01-x.md")]
    [InlineData("AB1-X.md")]
    [InlineData("AB1-x--y.md")]
    [InlineData("AB1_x.md")]
    [InlineData("AB123456789-x.md")]
    [InlineData("README.md")]
    [InlineData(".gitkeep")]
    public void ReadAll_RefusesAWrongName(string name)
    {
        Fragment(name, "### Added\nx\n");

        Assert.Contains("is no fragment name", Refused());
    }

    [Fact]
    public void ReadAll_RefusesAWronglySpelledDirectory()
    {
        Write("Changelog.d/AB1-x.md", "### Added\nx\n");

        Assert.Contains("must be spelled changelog.d/", Refused());
    }

    [Fact]
    public void ReadAll_RefusesANestedDirectory()
    {
        Write("changelog.d/sub/AB1-x.md", "### Added\nx\n");

        Assert.Contains("is a nested directory", Refused());
    }

    [Fact]
    public void ReadAll_RefusesASymlinkedFragment()
    {
        Write("elsewhere.md", "### Added\nx\n");
        Directory.CreateDirectory(Path.Combine(_root, "changelog.d"));
        File.CreateSymbolicLink(Path.Combine(_root, "changelog.d", "AB1-x.md"), Path.Combine(_root, "elsewhere.md"));

        Assert.Contains("is a symlink", Refused());
    }

    [Theory]
    [InlineData("### added\nx\n", "unknown section 'added'")]
    [InlineData("### Improved\nx\n", "unknown section 'Improved'")]
    [InlineData("category: Added\nx\n", "uses 'category:'")]
    [InlineData("\n### Added\nx\n", "has no section line")]
    [InlineData("Added\nx\n", "does not start with a section line")]
    [InlineData("### Added\n\n  \n", "has no entry text")]
    [InlineData("### Added\n## Heading\n", "holds a heading")]
    [InlineData("### Added\n<h2>x</h2>\n", "holds a heading")]
    [InlineData("### Added\nx\n---\n", "holds a heading underline or rule")]
    [InlineData("### Added\n```\nx\n```\n", "holds a code fence")]
    [InlineData("### Added\nx <!-- hidden -->\n", "holds an HTML comment")]
    [InlineData("### Added\r\nx\r\n", "holds a carriage return")]
    [InlineData("### Added\ntarget:\nx\n", "has an empty target line")]
    [InlineData("### Added\n\ntarget: CHANGELOG.md\nx\n", "holds a 'target:' line that is not the line right after")]
    [InlineData("### Added\nTarget: CHANGELOG.md\nx\n", "holds a 'target:' line that is not the line right after")]
    public void ReadAll_RefusesABrokenText(string text, string reason)
    {
        Fragment("AB1-x.md", text);

        var message = Refused();

        Assert.StartsWith("changelog.d/AB1-x.md ", message);
        Assert.Contains(reason, message);
    }

    [Fact]
    public void ReadAll_RefusesTooLongAndNonUtf8Text()
    {
        Fragment("AB1-x.md", "### Added\n" + new string('x', CkChangelogFragments.MaxCharacters));
        Assert.Contains("is longer than 20000 characters", Refused());

        File.Delete(Path.Combine(_root, "changelog.d", "AB1-x.md"));
        File.WriteAllBytes(Path.Combine(_root, "changelog.d", "AB2-y.md"), [0x23, 0x23, 0x23, 0x20, 0xff, 0x0a]);
        Assert.Contains("is not UTF-8", Refused());
    }

    [Theory]
    [InlineData("/etc/CHANGELOG.md", "is no relative path inside the repository")]
    [InlineData("C:/x/CHANGELOG.md", "is no relative path inside the repository")]
    [InlineData("src\\CHANGELOG.md", "is no relative path inside the repository")]
    [InlineData("../CHANGELOG.md", "leaves the repository or is not normalised")]
    [InlineData("src/./CHANGELOG.md", "leaves the repository or is not normalised")]
    [InlineData("src//CHANGELOG.md", "leaves the repository or is not normalised")]
    [InlineData("src/README.md", "is no CHANGELOG.md")]
    [InlineData("missing/CHANGELOG.md", "does not exist")]
    [InlineData("CHANGELOG.md/CHANGELOG.md", "cannot be read as a file")]
    [InlineData("folder/CHANGELOG.md", "is no regular file")]
    public void ReadAll_RefusesABadTarget(string target, string reason)
    {
        Directory.CreateDirectory(Path.Combine(_root, "folder", "CHANGELOG.md"));
        Fragment("AB1-x.md", $"### Added\ntarget: {target}\nx\n");

        var message = Refused();

        Assert.Contains($"its target '{target}' {reason}", message);
    }

    [Fact]
    public void ReadAll_RefusesATargetThroughASymlink()
    {
        var outside = Path.Combine(_root + "-outside");
        Directory.CreateDirectory(outside);
        try
        {
            File.WriteAllText(Path.Combine(outside, "CHANGELOG.md"), "# x\n");
            Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), outside);
            Fragment("AB1-x.md", "### Added\ntarget: linked/CHANGELOG.md\nx\n");

            Assert.Contains("goes through a symlink (linked)", Refused());
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void FindRepositoryRoot_FindsTheNearestGitEntry()
    {
        var modelDirectory = Path.Combine(_root, "src", "Model", "ConstructionKit");
        Directory.CreateDirectory(modelDirectory);
        var withoutGit = CkChangelogFragments.FindRepositoryRoot(modelDirectory);
        Assert.True(withoutGit == null || !withoutGit.StartsWith(_root, StringComparison.Ordinal));

        File.WriteAllText(Path.Combine(_root, ".git"), "gitdir: elsewhere\n"); // a worktree has a .git file
        Assert.Equal(Path.GetFullPath(_root), CkChangelogFragments.FindRepositoryRoot(modelDirectory));
    }

    // ------------------------------------------------------------------ parity with the shared collector

    public static TheoryData<string> GoldenCaseNames()
    {
        var data = new TheoryData<string>();
        foreach (var testCase in LoadGolden()["cases"]!)
        {
            data.Add((string)testCase["name"]!);
        }

        return data;
    }

    private static JObject LoadGolden() =>
        JObject.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "sampleData", "changelog",
            "collector-golden.json")));

    /// <summary>
    ///     The fragment entries of a CK model section equal the collector's render of the same fragments: the text
    ///     from the first "### " line below the version heading up to the next "## " heading (trailing line breaks
    ///     aside; the heading itself keeps the CK form "## v - date"). The recorded outputs and their source commit
    ///     are in sampleData/changelog/collector-golden.json.
    /// </summary>
    [Theory]
    [MemberData(nameof(GoldenCaseNames))]
    public void Generate_WritesTheFragmentEntriesAsTheSharedCollector(string caseName)
    {
        var golden = LoadGolden();
        Assert.StartsWith("octo-pipeline-templates commit 73685ad5", (string)golden["source"]!);
        var testCase = golden["cases"]!.Single(c => (string)c["name"]! == caseName);
        var target = (string?)testCase["target"];
        foreach (var fragment in (JObject)testCase["fragments"]!)
        {
            Fragment(fragment.Key["changelog.d/".Length..], (string)fragment.Value!);
        }

        if (target != null)
        {
            Write(target, "# Changelog\n");
        }

        var fragments = CkChangelogFragments.ReadAll(_root).Where(f => f.Target == target).ToList();
        var content = _generator.Generate(null, new CkVersion((string)testCase["version"]!), Date,
            CkSemVerLevel.None, [], null, null, fragments);

        Assert.Equal(EntriesBelowHeading((string)testCase["collectorOutput"]!, (string)testCase["version"]!),
            EntriesBelowHeading(content, (string)testCase["version"]!));
    }

    private static string EntriesBelowHeading(string changelog, string version)
    {
        var heading = changelog.IndexOf($"\n## {version} ", StringComparison.Ordinal);
        Assert.True(heading >= 0, $"no heading of {version}");
        var start = changelog.IndexOf("\n### ", heading, StringComparison.Ordinal) + 1;
        var end = changelog.IndexOf("\n## ", start, StringComparison.Ordinal);
        return changelog[start..(end < 0 ? changelog.Length : end)].TrimEnd('\n');
    }

    // ------------------------------------------------------------------ generator with fragments

    [Fact]
    public void Generate_PutsFragmentsAfterTheGeneratedLinesAndOtherSectionsAfterTheGeneratedGroups()
    {
        Fragment("AB20-b.md", "### Fixed\nfix b\n");
        Fragment("AB20-a.md", "### Fixed\nfix a\n");
        Fragment("AB9-note.md", "### Changed\n**Lead (AB#9):** curated text.\n");
        Fragment("AB10-add.md", "### Added\n- add\n");
        Fragment("AB7-sec.md", "### Security\n- sec\n");
        var fragments = CkChangelogFragments.ReadAll(_root);

        var content = _generator.Generate(null, new CkVersion("2.0.0"), Date, CkSemVerLevel.Major, SampleChanges,
            null, null, fragments);

        Assert.Equal(
            "# Changelog\n\n## 2.0.0 - 2026-07-17\n\n_Required bump level: major._\n\n" +
            "### Breaking\n\n- Attribute 'Old-1' removed _(major — consumers reference the removed element)_\n\n" +
            "### Added\n\n- Enum value 'State-1/Standby' added _(minor — purely additive enum value)_\n\n- add\n\n" +
            "### Changed\n\n- Type 'Machine-1': description changed 'a' → 'b' _(patch — purely documentational change)_\n\n" +
            "**Lead (AB#9):** curated text.\n\n" +
            "### Fixed\n\nfix a\n\nfix b\n\n" +
            "### Security\n\n- sec\n",
            content);
    }

    [Fact]
    public void Generate_FragmentsOfASectionWithoutGeneratedLinesGetTheirOwnGroup()
    {
        Fragment("AB1-ch.md", "### Changed\nonly a fragment\n");
        var fragments = CkChangelogFragments.ReadAll(_root);
        IReadOnlyList<CkClassifiedModelChange> onlyAdded = [SampleChanges[1]];

        var content = _generator.Generate("# Changelog\n\n## 1.0.0 - 2025-11-01\n\n- initial\n", new CkVersion("1.1.0"),
            Date, CkSemVerLevel.Minor, onlyAdded, null, null, fragments);

        Assert.Equal(
            "# Changelog\n\n## 1.1.0 - 2026-07-17\n\n_Required bump level: minor._\n\n" +
            "### Added\n\n- Enum value 'State-1/Standby' added _(minor — purely additive enum value)_\n\n" +
            "### Changed\n\nonly a fragment\n\n" +
            "## 1.0.0 - 2025-11-01\n\n- initial\n",
            content);
    }

    [Fact]
    public void HasSection_FindsOnlyAWholeVersionHeading()
    {
        const string existing = "# Changelog\n\n## 1.10.0 - 2026-01-01\n\n### Added\n\n- x\n";

        Assert.True(_generator.HasSection(existing, new CkVersion("1.10.0")));
        Assert.False(_generator.HasSection(existing, new CkVersion("1.1.0")));
        Assert.False(_generator.HasSection(null, new CkVersion("1.10.0")));
    }

    [Fact]
    public void GetUngeneratedLines_AGeneratedSection_HasNone()
    {
        var content = _generator.Generate("# Changelog\n\n## 1.0.0 - 2025-11-01\n\n- initial\n", new CkVersion("2.0.0"),
            Date, CkSemVerLevel.Major, SampleChanges, "Version bump without structural model change.");

        Assert.Empty(_generator.GetUngeneratedLines(content, new CkVersion("2.0.0")));
        Assert.Empty(_generator.GetUngeneratedLines(content, new CkVersion("3.0.0")));
        Assert.Empty(_generator.GetUngeneratedLines(null, new CkVersion("2.0.0")));
    }

    [Fact]
    public void GetUngeneratedLines_ACollectedSection_NamesTheFragmentLines()
    {
        Fragment("AB1-add.md", "### Added\n- add\n");
        Fragment("AB2-fix.md", "### Fixed\nfix a\n  continued\n");
        var fragments = CkChangelogFragments.ReadAll(_root);

        var content = _generator.Generate("# Changelog\n\n## 1.0.0 - 2025-11-01\n\n- initial\n", new CkVersion("2.0.0"),
            Date, CkSemVerLevel.Major, SampleChanges, null, null, fragments);

        Assert.Equal(["- add", "### Fixed", "fix a", "  continued"],
            _generator.GetUngeneratedLines(content, new CkVersion("2.0.0")));
        Assert.Equal(["- initial"], _generator.GetUngeneratedLines(content, new CkVersion("1.0.0")));
    }

    // ------------------------------------------------------------------ regression: no fragments, no change

    public static TheoryData<string?, string, string?, bool, string> RegressionCases() => new()
    {
        // Snapshots of the output before fragments existed
        {
            null, "2.0.0", null, true,
            "# Changelog\n\n## 2.0.0 - 2026-07-17\n\n_Required bump level: major._\n\n" +
            "### Breaking\n\n- Attribute 'Old-1' removed _(major — consumers reference the removed element)_\n\n" +
            "### Added\n\n- Enum value 'State-1/Standby' added _(minor — purely additive enum value)_\n\n" +
            "### Changed\n\n- Type 'Machine-1': description changed 'a' → 'b' _(patch — purely documentational change)_\n"
        },
        {
            "# Changelog\n\n## 1.0.0 - 2025-11-01\n\n- initial\n", "1.1.0", "Version bump without structural model change.",
            false,
            "# Changelog\n\n## 1.1.0 - 2026-07-17\n\n_Version bump without structural model change._\n\n" +
            "## 1.0.0 - 2025-11-01\n\n- initial\n"
        }
    };

    [Theory]
    [MemberData(nameof(RegressionCases))]
    public void Generate_WithoutFragments_IsByteIdenticalToTheOutputBeforeFragments(string? existing, string version,
        string? note, bool withChanges, string expected)
    {
        IReadOnlyList<CkClassifiedModelChange> changes = withChanges ? SampleChanges : [];
        var level = withChanges ? CkSemVerLevel.Major : CkSemVerLevel.None;

        Assert.Equal(expected, _generator.Generate(existing, new CkVersion(version), Date, level, changes, note));
        Assert.Equal(expected, _generator.Generate(existing, new CkVersion(version), Date, level, changes, note, null,
            null));
        Assert.Equal(expected, _generator.Generate(existing, new CkVersion(version), Date, level, changes, note, null,
            []));
    }
}
