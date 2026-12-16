using Meshmakers.Octo.ConstructionKit.Contracts;

namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>
///     ValidateVersion with changelog fragments: the fragments whose target is the model's CHANGELOG.md go into the
///     section of the declared version and are deleted; invalid fragments, targets that are no model, a published
///     version and an existing section fail with a clear message; without fragments nothing changes.
/// </summary>
public sealed partial class ValidateVersionCommandTests
{
    private const string ModelChangelogTarget = "src/CHANGELOG.md";

    private string ModelChangelogPath => Path.Combine(_sourceDir, "CHANGELOG.md");

    private string FragmentDirectory => Path.Combine(_root, "changelog.d");

    /// <summary>Makes the temp root a repository root (a .git entry) so ValidateVersion reads its changelog.d/.</summary>
    private void MakeRepository() => Directory.CreateDirectory(Path.Combine(_root, ".git"));

    private void WriteFragment(string name, string text)
    {
        Directory.CreateDirectory(FragmentDirectory);
        File.WriteAllText(Path.Combine(FragmentDirectory, name), text);
    }

    private string[] FragmentNames() => Directory.Exists(FragmentDirectory)
        ? Directory.GetFiles(FragmentDirectory).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal).ToArray()
        : [];

    private void WriteReleasedModelChangelog() =>
        File.WriteAllText(ModelChangelogPath, "# Changelog\n\n## 1.0.0 - 2026-01-01\n\n- initial\n");

    [Fact]
    public async Task Fragments_WithChangelog_AreWrittenIntoTheNewSectionAndDeleted_OtherFragmentsStay()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB20-fix.md", $"### Fixed\ntarget: {ModelChangelogTarget}\nfix b\n");
        WriteFragment("AB3-lead.md", $"### Changed\ntarget: {ModelChangelogTarget}\n**Lead:** curated text.\n");
        WriteFragment("AB5-root.md", "### Added\nroot entry\n");

        await RunAsync("-p", _sourceDir, "-cl", "-o", _reportPath);

        var changelog = File.ReadAllText(ModelChangelogPath);
        var section = changelog[..changelog.IndexOf("## 1.0.0", StringComparison.Ordinal)];
        Assert.StartsWith("# Changelog\n\n## 2.0.0 - ", section);
        Assert.Contains("### Breaking\n\n- Enum value", section);
        Assert.EndsWith("### Changed\n\n**Lead:** curated text.\n\n### Fixed\n\nfix b\n\n", section);
        Assert.DoesNotContain("target:", changelog);
        Assert.DoesNotContain("root entry", changelog);
        Assert.EndsWith("## 1.0.0 - 2026-01-01\n\n- initial\n", changelog);
        Assert.Equal(["AB5-root.md"], FragmentNames());
    }

    [Fact]
    public async Task Fragments_AllCollected_RemoveTheEmptyDirectory()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- a\n");

        await RunAsync("-p", _sourceDir, "-cl");

        Assert.Contains("### Added\n\n- a\n", File.ReadAllText(ModelChangelogPath));
        Assert.False(Directory.Exists(FragmentDirectory));
    }

    [Fact]
    public async Task Fragments_OnFirstPublication_AreWrittenBelowTheNote()
    {
        MakeRepository();
        WriteSource("1.0.0");
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- first model\n");
        File.WriteAllText(ModelChangelogPath, "# Changelog\n\n");

        await RunAsync("-p", _sourceDir, "-cl");

        var changelog = File.ReadAllText(ModelChangelogPath);
        Assert.Matches(@"^# Changelog\n\n## 1\.0\.0 - \d{4}-\d{2}-\d{2}\n\n_Initial publication\._\n\n### Added\n\n- first model\n$",
            changelog);
        Assert.False(Directory.Exists(FragmentDirectory));
    }

    [Fact]
    public async Task Fragments_WithoutChangelogFlag_StayAndTheReportSaysSo()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- a\n");

        await RunAsync("-p", _sourceDir, "-o", _reportPath);

        Assert.Contains("OCTO-CK108: 1 changelog fragment(s) wait for this model (changelog.d/AB1-a.md)", ReadReport());
        Assert.Equal(["AB1-a.md"], FragmentNames());
        Assert.Equal("# Changelog\n\n## 1.0.0 - 2026-01-01\n\n- initial\n", File.ReadAllText(ModelChangelogPath));
    }

    [Theory]
    [InlineData("-cl")]
    [InlineData("-rcf")]
    public async Task Fragment_ForAnAlreadyPublishedVersion_FailsWithCk106(string flag)
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- a\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, flag));

        Assert.Contains("OCTO-CK106", exception.Message);
        Assert.Contains("declared version 1.0.0 is already published", exception.Message);
        Assert.Equal("# Changelog\n\n## 1.0.0 - 2026-01-01\n\n- initial\n", File.ReadAllText(ModelChangelogPath));
        Assert.Equal(["AB1-a.md"], FragmentNames());
    }

    [Fact]
    public async Task Fragment_ForAnAlreadyPublishedVersion_WithoutFlags_IsAWarningOnly()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- a\n");

        await RunAsync("-p", _sourceDir, "-o", _reportPath);

        Assert.Contains("OCTO-CK106", ReadReport());
        Assert.Equal(["AB1-a.md"], FragmentNames());
    }

    [Fact]
    public async Task UncollectedFragments_OfAnUnpublishedVersion_FailTheRequireCollectedRunWithCk108()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- a\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-rcf"));

        Assert.Contains("OCTO-CK108", exception.Message);
        Assert.Contains("run ValidateVersion with --changelog", exception.Message);
        Assert.Equal(["AB1-a.md"], FragmentNames());

        // Collected with --changelog, the publishing run passes
        await RunAsync("-p", _sourceDir, "-cl");
        await RunAsync("-p", _sourceDir, "-rcf");
        Assert.Empty(FragmentNames());
    }

    [Fact]
    public async Task Fragment_TargetingADirectoryWithoutModel_FailsWithCk105()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteSource("2.0.0", removeEnumValue: true);
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        File.WriteAllText(Path.Combine(_root, "docs", "CHANGELOG.md"), "# Changelog\n");
        WriteFragment("AB1-a.md", "### Added\ntarget: docs/CHANGELOG.md\n- a\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-cl"));

        Assert.Contains("OCTO-CK105", exception.Message);
        Assert.Contains("targets 'docs/CHANGELOG.md', which is no CK model changelog", exception.Message);
        Assert.False(File.Exists(ModelChangelogPath));
        Assert.Equal(["AB1-a.md"], FragmentNames());
    }

    [Fact]
    public async Task Fragment_TargetingAModelThatDoesNotExist_FailsWithCk105()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", "### Added\ntarget: src/Gone/CHANGELOG.md\n- a\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-cl"));

        Assert.Contains("OCTO-CK105", exception.Message);
        Assert.Contains("changelog.d/AB1-a.md its target 'src/Gone/CHANGELOG.md' does not exist", exception.Message);
        Assert.False(File.Exists(ModelChangelogPath));
    }

    [Fact]
    public async Task InvalidFragment_OfAnotherChangelog_FailsTheRunAsTheCollectorDoes()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", "### Improved\nroot entry\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-cl"));

        Assert.Contains("OCTO-CK105", exception.Message);
        Assert.Contains("names the unknown section 'Improved'", exception.Message);
    }

    [Fact]
    public async Task Fragments_WhenTheSectionOfTheDeclaredVersionExists_FailWithCk107AndNothingIsWritten()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteSource("2.0.0", removeEnumValue: true);
        await RunAsync("-p", _sourceDir, "-cl");
        var written = File.ReadAllText(ModelChangelogPath);
        WriteFragment("AB1-a.md", $"### Added\ntarget: {ModelChangelogTarget}\n- late\n");

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-cl"));

        Assert.Contains("OCTO-CK107", exception.Message);
        Assert.Equal(written, File.ReadAllText(ModelChangelogPath));
        Assert.Equal(["AB1-a.md"], FragmentNames());
    }

    [Fact]
    public async Task SecondChangelogRun_AfterTheFragmentsWereCollected_FailsWithCk107AndKeepsTheCollectedText()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        WriteFragment("AB1-a.md", $"### Fixed\ntarget: {ModelChangelogTarget}\ncollected text\n");
        await RunAsync("-p", _sourceDir, "-cl");
        var collected = File.ReadAllText(ModelChangelogPath);
        Assert.Contains("### Fixed\n\ncollected text\n", collected);

        var exception = await Assert.ThrowsAsync<ModelValidationException>(() => RunAsync("-p", _sourceDir, "-cl"));

        Assert.Contains("OCTO-CK107", exception.Message);
        Assert.Contains("the generator does not write", exception.Message);
        Assert.Equal(collected, File.ReadAllText(ModelChangelogPath));

        // Without --changelog the run stays valid and leaves the section alone
        await RunAsync("-p", _sourceDir);
        Assert.Equal(collected, File.ReadAllText(ModelChangelogPath));
    }

    [Fact]
    public async Task SecondChangelogRun_OverAGeneratedSection_StaysIdempotent()
    {
        MakeRepository();
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        await RunAsync("-p", _sourceDir, "-cl");
        var first = File.ReadAllText(ModelChangelogPath);

        await RunAsync("-p", _sourceDir, "-cl");

        Assert.Equal(first, File.ReadAllText(ModelChangelogPath));
    }

    [Fact]
    public async Task WithoutFragmentsOfTheModel_TheChangelogIsByteIdenticalToARunOutsideARepository()
    {
        WriteSource("1.0.0");
        await PublishBaselineAsync();
        WriteReleasedModelChangelog();
        WriteSource("2.0.0", removeEnumValue: true);
        await RunAsync("-p", _sourceDir, "-cl");
        var outsideRepository = File.ReadAllBytes(ModelChangelogPath);

        WriteReleasedModelChangelog();
        MakeRepository();
        WriteFragment("AB5-root.md", "### Added\nroot entry\n");
        await RunAsync("-p", _sourceDir, "-cl");

        Assert.Equal(outsideRepository, File.ReadAllBytes(ModelChangelogPath));
        Assert.Equal(["AB5-root.md"], FragmentNames());
    }
}
