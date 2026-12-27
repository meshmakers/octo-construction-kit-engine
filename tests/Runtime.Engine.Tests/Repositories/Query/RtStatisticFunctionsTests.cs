using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Tests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Repositories.Query;

/// <summary>
///     AB#11250: statistics over an empty set have no minimum, maximum and average (null) instead of failing with
///     "Sequence contains no elements"; count and sum are 0. Missing values count as 0, as before.
/// </summary>
public class RtStatisticFunctionsTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    private const string Amount = "DataCount";
    private const string Group = "Designation";
    private const string Location = "LocationX";

    [Fact]
    public async Task ResultAggregation_OfAnEmptySet_HasNoMinimumMaximumAndAverage()
    {
        var result = (await FunctionsAsync(AllStatistics(new AggregationInput()))).CalculateResultAggregation([])!;

        Assert.Equal(0, result.Count);
        Assert.Equal(0, Assert.Single(result.CountStatistics).Value);
        Assert.Null(Assert.Single(result.MinStatistics).Value);
        Assert.Null(Assert.Single(result.MaxStatistics).Value);
        Assert.Null(Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.SumStatistics).Value);
        Assert.Equal(Amount, Assert.Single(result.MinStatistics).AttributePath);
    }

    [Fact]
    public async Task ResultAggregation_OfASetWithValues_IsUnchanged()
    {
        var result = (await FunctionsAsync(AllStatistics(new AggregationInput())))
            .CalculateResultAggregation([Entity(10, "a"), Entity(-4, "a"), Entity(3, "a")])!;

        Assert.Equal(3, result.Count);
        Assert.Equal(3, Assert.Single(result.CountStatistics).Value);
        Assert.Equal(-4m, Assert.Single(result.MinStatistics).Value);
        Assert.Equal(10m, Assert.Single(result.MaxStatistics).Value);
        Assert.Equal(3m, Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(9m, Assert.Single(result.SumStatistics).Value);
    }

    [Fact]
    public async Task ResultAggregation_OfEntitiesWithoutAValue_CountsThemAsZero()
    {
        // Unchanged behaviour: the set is not empty, so nothing fails; a null or missing value enters as 0.
        var result = (await FunctionsAsync(AllStatistics(new AggregationInput())))
            .CalculateResultAggregation([Entity(null, "a"), new RtEntity(TestCkIds.RtCkSensorTypeId, OctoObjectId.GenerateNewId())])!;

        Assert.Equal(2, result.Count);
        Assert.Equal(0, Assert.Single(result.CountStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.MinStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.MaxStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.AvgStatistics).Value);
        Assert.Equal(0m, Assert.Single(result.SumStatistics).Value);
    }

    [Fact]
    public async Task FieldAggregation_OfAnEmptySet_HasNoGroup()
    {
        Assert.Empty((await GroupFunctionsAsync()).CalculateFieldAggregation([]));
    }

    [Fact]
    public async Task FieldAggregation_WithAGroupWithoutValues_CountsThemAsZero()
    {
        var groups = (await GroupFunctionsAsync())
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

    /// <summary>
    ///     AB#9580: a Double attribute enters the statistics as the .NET 10 decimal (0.1d is 0.1m, not
    ///     0.1000000000000000055...), because .NET 11 converts a double to decimal exactly.
    /// </summary>
    [Fact]
    public async Task ResultAggregation_OverDoubleValues_UsesTheNet10Decimals()
    {
        var input = new AggregationInput();
        input.MinAttributePaths(Location).MaxAttributePaths(Location).AvgAttributePaths(Location)
            .SumAttributePaths(Location);
        var result = (await FunctionsAsync(input))
            .CalculateResultAggregation([LocationEntity(0.1d), LocationEntity(2.675d), LocationEntity(0.2d)])!;

        Assert.Equal(0.1m, Assert.Single(result.MinStatistics).Value);
        Assert.Equal(2.675m, Assert.Single(result.MaxStatistics).Value);
        Assert.Equal(2.975m, Assert.Single(result.SumStatistics).Value);
        Assert.Equal(2.975m / 3, Assert.Single(result.AvgStatistics).Value);
    }

    private static RtEntity LocationEntity(double x) =>
        new(TestCkIds.RtCkSensorTypeId, OctoObjectId.GenerateNewId(),
            new Dictionary<string, object?> { [Location] = x, [Group] = "a" });

    private static T AllStatistics<T>(T input) where T : AggregationInput
    {
        input.CountAttributePaths(Amount).MinAttributePaths(Amount).MaxAttributePaths(Amount)
            .AvgAttributePaths(Amount).SumAttributePaths(Amount);
        return input;
    }

    private async Task<RtStatisticFunctions<RtEntity>> FunctionsAsync(AggregationInput input) =>
        new(await fixture.GetCacheServiceAsync(), fixture.TenantId, input, null);

    private async Task<RtStatisticFunctions<RtEntity>> GroupFunctionsAsync() =>
        new(await fixture.GetCacheServiceAsync(), fixture.TenantId, null,
            AllStatistics(new FieldAggregationInput([Group]) { ResolveEnumValuesToNames = false }));

    private static RtEntity Entity(int? amount, string group) =>
        new(TestCkIds.RtCkSensorTypeId, OctoObjectId.GenerateNewId(),
            new Dictionary<string, object?> { [Amount] = amount, [Group] = group });
}
