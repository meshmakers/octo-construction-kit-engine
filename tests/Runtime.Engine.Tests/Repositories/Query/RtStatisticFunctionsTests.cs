using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Repositories.Query;

/// <summary>
///     AB#11250: statistics over an empty set have no minimum, maximum and average (null) instead of failing with
///     "Sequence contains no elements"; count and sum are 0. Missing values count as 0, as before.
/// </summary>
public class RtStatisticFunctionsTests
{
    private const string Amount = "Amount";
    private const string Group = "Group";

    [Fact]
    public void ResultAggregation_OfAnEmptySet_HasNoMinimumMaximumAndAverage()
    {
        var result = Functions(AllStatistics(new AggregationInput())).CalculateResultAggregation([])!;

        Assert.Equal(0, result.Count);
        Assert.Equal(0, Assert.Single(result.CountStatistics).Value);
        Assert.Null(Assert.Single(result.MinStatistics).Value);
        Assert.Null(Assert.Single(result.MaxStatistics).Value);
        Assert.Null(Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.SumStatistics).Value);
        Assert.Equal(Amount, Assert.Single(result.MinStatistics).AttributePath);
    }

    [Fact]
    public void ResultAggregation_OfASetWithValues_IsUnchanged()
    {
        var result = Functions(AllStatistics(new AggregationInput()))
            .CalculateResultAggregation([Entity(10, "a"), Entity(-4, "a"), Entity(3, "a")])!;

        Assert.Equal(3, result.Count);
        Assert.Equal(3, Assert.Single(result.CountStatistics).Value);
        Assert.Equal(-4m, Assert.Single(result.MinStatistics).Value);
        Assert.Equal(10m, Assert.Single(result.MaxStatistics).Value);
        Assert.Equal(3m, Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(9m, Assert.Single(result.SumStatistics).Value);
    }

    [Fact]
    public void ResultAggregation_OfEntitiesWithoutAValue_CountsThemAsZero()
    {
        // Unchanged behaviour: the set is not empty, so nothing fails; a null or missing value enters as 0.
        var result = Functions(AllStatistics(new AggregationInput()))
            .CalculateResultAggregation([Entity(null, "a"), new RtEntity()])!;

        Assert.Equal(2, result.Count);
        Assert.Equal(0, Assert.Single(result.CountStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.MinStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.MaxStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.SumStatistics).Value);
    }

    [Fact]
    public void FieldAggregation_OfAnEmptySet_HasNoGroup()
    {
        Assert.Empty(GroupFunctions().CalculateFieldAggregation([]));
    }

    [Fact]
    public void FieldAggregation_WithAGroupWithoutValues_CountsThemAsZero()
    {
        var groups = GroupFunctions()
            .CalculateFieldAggregation([Entity(5, "a"), Entity(7, "a"), Entity(null, "b")])
            .ToDictionary(g => (string)g.Keys.Single()!);

        Assert.Equal(["a", "b"], groups.Keys.Order());
        Assert.Equal(5m, Assert.Single(groups["a"].MinStatistics).Value);
        Assert.Equal(7m, Assert.Single(groups["a"].MaxStatistics).Value);
        Assert.Equal(6m, Assert.Single(groups["a"].AvgStatistics).Value);
        Assert.Equal(1, groups["b"].Count);
        Assert.Equal(0, Assert.Single(groups["b"].CountStatistics).Value);
        Assert.Equal(0m, Assert.Single(groups["b"].MinStatistics).Value);
        Assert.Equal(0m, Assert.Single(groups["b"].MaxStatistics).Value);
        Assert.Equal(0m, Assert.Single(groups["b"].AvgStatistics).Value);
        Assert.Equal(0m, Assert.Single(groups["b"].SumStatistics).Value);
    }

    private static T AllStatistics<T>(T input) where T : AggregationInput
    {
        input.CountAttributePaths(Amount).MinAttributePaths(Amount).MaxAttributePaths(Amount)
            .AvgAttributePaths(Amount).SumAttributePaths(Amount);
        return input;
    }

    private static RtStatisticFunctions<RtEntity> Functions(AggregationInput input) =>
        new(A.Fake<ICkCacheService>(), "tenant", input, null);

    private static RtStatisticFunctions<RtEntity> GroupFunctions() =>
        new(A.Fake<ICkCacheService>(), "tenant", null,
            AllStatistics(new FieldAggregationInput([Group]) { ResolveEnumValuesToNames = false }));

    private static RtEntity Entity(int? amount, string group)
    {
        var entity = new RtEntity();
        entity.SetAttributeRawValue(Amount, amount);
        entity.SetAttributeRawValue(Group, group);
        return entity;
    }
}
