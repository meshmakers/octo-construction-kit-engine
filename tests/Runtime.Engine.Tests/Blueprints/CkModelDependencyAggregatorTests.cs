using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.Runtime.Engine.Blueprints;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
///     AB#11123: one range per CK model, the intersection of every declaration (highest floor, lowest ceiling),
///     independent of the order of the blueprints; ranges that do not overlap are a conflict.
/// </summary>
public class CkModelDependencyAggregatorTests
{
    private static BlueprintMetaRootDto Blueprint(string id, params string[] ckDependencies) => new()
    {
        BlueprintId = new BlueprintId(id),
        CkModelDependencies = ckDependencies.Select(d => new CkModelIdVersionRange(d)).ToList()
    };

    private static string Single(CkModelDependencyAggregation result, string model) =>
        Assert.Single(result.Dependencies, d => d.Name == model).ModelVersionRange.ToString();

    [Theory]
    // AB#11123 shape: EnergyCommunity.Base declares the lower floor, EdaIntegration the higher one.
    [InlineData("[2.0,3.0)", "[2.2,3.0)", "[2.2,3.0)")]
    [InlineData("[2.2,3.0)", "[2.0,3.0)", "[2.2,3.0)")]
    // floor of one declaration, ceiling of the other: a combined range
    [InlineData("[2.2,3.0)", "[2.0,2.5)", "[2.2.0,2.5.0)")]
    [InlineData("[2.0,2.5)", "[2.2,3.0)", "[2.2.0,2.5.0)")]
    // open-ended and simple-version forms
    [InlineData("2.0", "[2.2,3.0)", "[2.2,3.0)")]
    [InlineData("2.3", "[2.2,3.0)", "[2.3.0,3.0.0)")]
    [InlineData("(,3.0)", "[2.2,)", "[2.2.0,3.0.0)")]
    // the same floor: the exclusive bound is the stricter one
    [InlineData("[2.2,3.0)", "(2.2,3.0)", "(2.2,3.0)")]
    // an exact version inside the other range
    [InlineData("[2.4]", "[2.2,3.0)", "[2.4]")]
    [InlineData("[2.2,3.0]", "[3.0,4.0)", "[3.0.0]")]
    public void Aggregate_TwoDeclarations_IntersectsInEitherOrder(string first, string second, string expected)
    {
        var forward = CkModelDependencyAggregator.Aggregate(
        [
            Blueprint("A.Base-1.0.0", $"Basic.Energy-{first}"),
            Blueprint("A.Root-1.0.0", $"Basic.Energy-{second}")
        ]);
        var backward = CkModelDependencyAggregator.Aggregate(
        [
            Blueprint("A.Base-1.0.0", $"Basic.Energy-{second}"),
            Blueprint("A.Root-1.0.0", $"Basic.Energy-{first}")
        ]);

        Assert.Empty(forward.Conflicts);
        Assert.Empty(backward.Conflicts);
        var forwardRange = new CkVersionRange(Single(forward, "Basic.Energy"));
        var backwardRange = new CkVersionRange(Single(backward, "Basic.Energy"));
        var expectedRange = new CkVersionRange(expected);
        Assert.Equal(expectedRange.MinVersion, forwardRange.MinVersion);
        Assert.Equal(expectedRange.MaxVersion, forwardRange.MaxVersion);
        Assert.Equal(expectedRange.MinInclusive, forwardRange.MinInclusive);
        Assert.Equal(expectedRange.MaxInclusive, forwardRange.MaxInclusive);
        Assert.Equal(forwardRange.MinVersion, backwardRange.MinVersion);
        Assert.Equal(forwardRange.MaxVersion, backwardRange.MaxVersion);
        Assert.Equal(forwardRange.MinInclusive, backwardRange.MinInclusive);
        Assert.Equal(forwardRange.MaxInclusive, backwardRange.MaxInclusive);
    }

    [Theory]
    [InlineData("[1.0,2.0)", "[2.2,3.0)")] // two majors
    [InlineData("[2.0,2.2)", "[2.2,3.0)")] // touching, the shared bound is excluded on one side
    [InlineData("(2.2,3.0)", "[2.2]")]
    public void Aggregate_RangesDoNotOverlap_ReportsAConflictNamingBothBlueprints(string first, string second)
    {
        var result = CkModelDependencyAggregator.Aggregate(
        [
            Blueprint("A.Base-1.0.0", $"Basic.Energy-{first}", "System-[2.4,3.0)"),
            Blueprint("A.Root-1.0.0", $"Basic.Energy-{second}")
        ]);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Contains("'Basic.Energy'", conflict);
        Assert.Contains($"{first} (A.Base-1.0.0)", conflict);
        Assert.Contains($"{second} (A.Root-1.0.0)", conflict);
        // The model in conflict is not in the result; the others are.
        Assert.DoesNotContain(result.Dependencies, d => d.Name == "Basic.Energy");
        Assert.Equal("[2.4,3.0)", Single(result, "System"));
    }

    [Fact]
    public void Aggregate_KeepsTheFirstAppearanceOrderAndTheDeclaredText()
    {
        var result = CkModelDependencyAggregator.Aggregate(
        [
            Blueprint("A.Base-1.0.0", "System-[2.4,3.0)", "Basic.Energy-[2.0,3.0)"),
            Blueprint("A.Root-1.0.0", "Locations.Austria-[1.1,2.0)", "Basic.Energy-[2.2,3.0)", "System-[2.4,3.0)")
        ]);

        Assert.Empty(result.Conflicts);
        Assert.Equal(["System", "Basic.Energy", "Locations.Austria"], result.Dependencies.Select(d => d.Name));
        Assert.Equal("[2.2,3.0)", Single(result, "Basic.Energy"));
    }

    [Fact]
    public void Aggregate_BlueprintsWithoutDependencies_AreEmpty()
    {
        var result = CkModelDependencyAggregator.Aggregate(
            [new BlueprintMetaRootDto { BlueprintId = new BlueprintId("A.Root-1.0.0"), CkModelDependencies = null! }]);

        Assert.Empty(result.Dependencies);
        Assert.Empty(result.Conflicts);
    }
}
