using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.ModelCatalogs;

/// <summary>
///     AB#10363: the catalog index writers that the compile-and-publish golden test does not reach write LF on every
///     platform: the GitHub catalog's index merges (<see cref="GitHubCatalog" />) and the unpublish index
///     (<see cref="CatalogUnpublishIndex" />: <c>withdrawn.json</c> and the pruned version index). On Linux the default
///     newline is LF already, so these assertions guard the Windows runs.
/// </summary>
public class CatalogIndexLineEndingTests
{
    private static readonly CkModelId Version1 = new("TestModel", "1.0.0");
    private static readonly CkModelId Version2 = new("TestModel", "1.0.1");

    [Fact]
    public void GitHubCatalog_IndexMerges_WriteLfOnly()
    {
        var versions = GitHubCatalog.MergeModelVersionsCatalog(null, Version1, "Test library");
        versions = GitHubCatalog.MergeModelVersionsCatalog(versions, Version2, "Test library");
        var library = GitHubCatalog.MergeModelLibraryCatalog(null, Version1);
        var root = GitHubCatalog.MergeRootCatalog(null, Version1);

        AssertIndentedLfOnly(versions);
        AssertIndentedLfOnly(library);
        AssertIndentedLfOnly(root);
    }

    [Fact]
    public void CatalogUnpublishIndex_WithdrawnFileAndPrunedVersionIndex_WriteLfOnly()
    {
        var withdrawn = CatalogUnpublishIndex.AddWithdrawn(null, Version1, "broken build");
        withdrawn = CatalogUnpublishIndex.AddWithdrawn(withdrawn, Version2, "broken build");
        var versions = GitHubCatalog.MergeModelVersionsCatalog(null, Version1, "Test library");
        versions = GitHubCatalog.MergeModelVersionsCatalog(versions, Version2, "Test library");
        var pruned = CatalogUnpublishIndex.RemoveVersion(versions, Version2, out var majorEmpty);

        Assert.False(majorEmpty);
        AssertIndentedLfOnly(withdrawn);
        AssertIndentedLfOnly(pruned);
    }

    private static void AssertIndentedLfOnly(string? json)
    {
        Assert.NotNull(json);
        Assert.DoesNotContain('\r', json);
        Assert.Contains('\n', json);
    }
}
