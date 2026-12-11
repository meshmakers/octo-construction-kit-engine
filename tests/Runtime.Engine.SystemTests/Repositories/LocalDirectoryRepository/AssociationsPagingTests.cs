using System.Linq.Expressions;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Local;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Repositories.Local;
using Meshmakers.Octo.Runtime.Engine.SystemTests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.SystemTests.Repositories.LocalDirectoryRepository;

/// <summary>
///     The item form of the association records of several origins with a page (take &gt; 0): every origin gets the
///     items, order and total of the form without take paged in memory, and the data source is asked for at most
///     skip + take records per origin - for both directions together as well, where the inbound records come first.
/// </summary>
public class AssociationsPagingTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    public static TheoryData<GraphDirections, int?, int> Pages()
    {
        var data = new TheoryData<GraphDirections, int?, int>();
        foreach (var direction in new[] { GraphDirections.Inbound, GraphDirections.Outbound, GraphDirections.Any })
        {
            foreach (var (skip, take) in new (int?, int)[] { (null, 1), (0, 3), (2, 3), (4, 3), (5, 2), (6, 1), (10, 2) })
            {
                data.Add(direction, skip, take);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public async Task APage_HasTheItemsOrderAndTotalOfTheUnpagedForm(GraphDirections direction, int? skip, int take)
    {
        var (repository, _, origins) = await CreateZonesWithSensorsAsync();

        foreach (var roleId in new RtCkId<CkAssociationRoleId>?[] { null, SystemCkIds.RtCkParentChildRoleId })
        {
            var all = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
                RtAssociationExtendedQueryOptions.Create(direction, roleId));
            var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
                RtAssociationExtendedQueryOptions.Create(direction, roleId, skip: skip, take: take));

            foreach (var origin in origins)
            {
                Assert.Equal(all[origin].TotalCount, page[origin].TotalCount);
                Assert.Equal(all[origin].Items.Skip(skip ?? 0).Take(take).Select(a => a.AssociationId),
                    page[origin].Items.Select(a => a.AssociationId));
            }
        }
    }

    [Fact]
    public async Task APage_WithARelatedEntityFilter_HasTheItemsAndTotalOfTheUnpagedForm()
    {
        var (repository, _, origins) = await CreateZonesWithSensorsAsync();
        var firstZone = origins[0];

        foreach (var options in new Func<int?, int?, RtAssociationExtendedQueryOptions>[]
                 {
                     (skip, take) => RtAssociationExtendedQueryOptions.Create(GraphDirections.Inbound, null,
                         TestCkIds.RtCkSensorTypeId, (OctoObjectId?)null, skip, take),
                     (skip, take) => RtAssociationExtendedQueryOptions.Create(GraphDirections.Any, null,
                         null, firstZone.RtId, skip, take)
                 })
        {
            var all = await repository.GetRtAssociationsAsync(new LocalSession(), origins, options(null, null));
            var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins, options(1, 2));
            foreach (var origin in origins)
            {
                Assert.Equal(all[origin].TotalCount, page[origin].TotalCount);
                Assert.Equal(all[origin].Items.Skip(1).Take(2).Select(a => a.AssociationId),
                    page[origin].Items.Select(a => a.AssociationId));
            }
        }
    }

    [Fact]
    public async Task BothDirections_AskForTheOutboundRecordsTheInboundOnesLeftOfTheWindow()
    {
        var (repository, spy, origins) = await CreateZonesWithSensorsAsync();

        // Window skip 4 + take 2 = 6: the first zone has 5 inbound records (1 outbound one left), the second 2 (4), the
        // third none (6).
        var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Any, 4, 2));

        var zoneCalls = spy.Calls.Where(c => c.Limits.ContainsKey(origins[0].RtId)).ToList();
        Assert.Equal([RtAssociationParentKey.Target, RtAssociationParentKey.Origin],
            zoneCalls.Select(c => c.ParentKey));
        Assert.All(zoneCalls[0].Limits.Values, limit => Assert.Equal(6, limit));
        Assert.Equal(1, zoneCalls[1].Limits[origins[0].RtId]);
        Assert.Equal(4, zoneCalls[1].Limits[origins[1].RtId]);
        Assert.Equal(6, zoneCalls[1].Limits[origins[2].RtId]);
        Assert.All(spy.Calls, call => Assert.All(call.Returned,
            kvp => Assert.True(kvp.Value.Items.Count <= call.Limits.GetValueOrDefault(kvp.Key))));

        // 5 sensors, then the district: items 4 and 5 are the last sensor and the district.
        Assert.Equal(6, page[origins[0]].TotalCount);
        var secondPage = page[origins[0]].Items.ToList();
        Assert.Equal(2, secondPage.Count);
        Assert.Equal(origins[0].RtId, secondPage[0].TargetRtId);
        Assert.Equal(origins[0].RtId, secondPage[1].OriginRtId);
    }

    public static TheoryData<GraphDirections, int?, int, int> ExtremeWindows()
    {
        var data = new TheoryData<GraphDirections, int?, int, int>();
        foreach (var direction in new[] { GraphDirections.Inbound, GraphDirections.Outbound, GraphDirections.Any })
        {
            // skip, take and the limit the data source must be asked for: skip + take clamped to [take, int.MaxValue].
            data.Add(direction, int.MaxValue, int.MaxValue, int.MaxValue);
            data.Add(direction, int.MaxValue, 1, int.MaxValue);
            data.Add(direction, int.MaxValue - 1, 1, int.MaxValue);
            data.Add(direction, 1, int.MaxValue, int.MaxValue);
            data.Add(direction, -5, 2, 2);
            data.Add(direction, int.MinValue, 3, 3);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ExtremeWindows))]
    public async Task ExtremeSkipAndTake_DoNotOverflowTheLimit_AndKeepTheResultOfTheUnpagedForm(
        GraphDirections direction, int? skip, int take, int expectedLimit)
    {
        var (repository, spy, origins) = await CreateZonesWithSensorsAsync();

        // The form without take applies the same skip; the page is its items cut to take.
        var unpaged = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(direction, skip, null));
        spy.Calls.Clear();
        var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(direction, skip, take));

        Assert.NotEmpty(spy.Calls);
        Assert.All(spy.Calls.Where(c => c.ParentKey == RtAssociationParentKey.Target || direction != GraphDirections.Any),
            call => Assert.All(call.Limits.Values, limit => Assert.Equal(expectedLimit, limit)));
        Assert.All(spy.Calls, call => Assert.All(call.Limits.Values,
            limit => Assert.InRange(limit, 0, expectedLimit)));
        foreach (var origin in origins)
        {
            Assert.Equal(unpaged[origin].TotalCount, page[origin].TotalCount);
            Assert.Equal(unpaged[origin].Items.Take(take).Select(a => a.AssociationId),
                page[origin].Items.Select(a => a.AssociationId));
        }
    }

    [Theory]
    [InlineData(GraphDirections.Inbound)]
    [InlineData(GraphDirections.Outbound)]
    [InlineData(GraphDirections.Any)]
    public async Task ArchivedRecords_StayOutOfAPage_UnlessIncluded(GraphDirections direction)
    {
        var (repository, dataSource, origins) = await CreateZonesWithSensorsAsync();
        var firstZone = origins[0];

        // Archive two of the five inbound records of the first zone (as the archive delete of an entity does: the
        // records stay, with RtState Archived).
        var before = await repository.GetRtAssociationsAsync(new LocalSession(), [firstZone],
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Inbound));
        var archivedIds = before[firstZone].Items.Take(2).Select(a => a.AssociationId).ToList();
        await dataSource.RtAssociations.UpdateManyAsync(new LocalSession(), a => archivedIds.Contains(a.AssociationId),
            new RtAssociation { RtState = RtState.Archived });

        foreach (var includeArchived in new[] { false, true })
        {
            RtAssociationExtendedQueryOptions Options(int? skip, int? take)
            {
                var options = RtAssociationExtendedQueryOptions.Create(direction, skip, take);
                options.Global(includeArchived);
                return options;
            }

            var all = await repository.GetRtAssociationsAsync(new LocalSession(), origins, Options(null, null));
            foreach (var (skip, take) in new (int?, int)[] { (null, 1), (0, 3), (2, 3), (4, 3), (5, 2) })
            {
                var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins, Options(skip, take));
                foreach (var origin in origins)
                {
                    Assert.Equal(all[origin].TotalCount, page[origin].TotalCount);
                    Assert.Equal(all[origin].Items.Skip(skip ?? 0).Take(take).Select(a => a.AssociationId),
                        page[origin].Items.Select(a => a.AssociationId));
                    Assert.All(page[origin].Items,
                        a => Assert.True(includeArchived || a.RtState != RtState.Archived));
                }
            }

            if (direction != GraphDirections.Outbound)
            {
                // The archived records exist: they count only when included (5 sensors, 2 of them archived).
                var expected = (includeArchived ? 5 : 3) + (direction == GraphDirections.Any ? 1 : 0);
                Assert.Equal(expected, all[firstZone].TotalCount);
                Assert.Equal(includeArchived ? 2 : 0, all[firstZone].Items.Count(a => a.RtState == RtState.Archived));
            }
        }
    }

    [Theory]
    [InlineData(GraphDirections.Inbound)]
    [InlineData(GraphDirections.Outbound)]
    [InlineData(GraphDirections.Any)]
    public async Task ADataSourceThatReturnsMoreThanItsLimit_IsCutToTheLimit_AndKeepsTheResultOfTheUnpagedForm(
        GraphDirections direction)
    {
        var (repository, spy, origins) = await CreateZonesWithSensorsAsync();
        var all = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(direction));

        // The override ignores the limits it is asked for and returns every matching record of every parent.
        spy.IgnoreLimits = true;
        spy.Calls.Clear();
        foreach (var (skip, take) in new (int?, int)[] { (null, 1), (0, 3), (2, 3), (4, 2), (5, 1), (6, 1) })
        {
            var page = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
                RtAssociationExtendedQueryOptions.Create(direction, skip, take));

            // What the inbound read returned beyond its limit never makes the outbound limit negative.
            Assert.All(spy.Calls, call => Assert.All(call.Limits.Values, limit => Assert.True(limit >= 0)));
            foreach (var origin in origins)
            {
                Assert.Equal(all[origin].TotalCount, page[origin].TotalCount);
                Assert.Equal(all[origin].Items.Skip(skip ?? 0).Take(take).Select(a => a.AssociationId),
                    page[origin].Items.Select(a => a.AssociationId));
            }
        }

        if (direction != GraphDirections.Outbound)
        {
            // The override did return more than asked (the first zone has 5 inbound records, the small windows ask for
            // fewer); outbound alone has at most one record per origin, never more than a limit.
            Assert.Contains(spy.Calls, call => call.Returned.Any(kvp =>
                kvp.Value.Items.Count > call.Limits.GetValueOrDefault(kvp.Key)));
        }
    }

    // Three zones (5, 2 and 0 sensors) below one district, all new in the shared repository. Origins: the zones, then
    // the district.
    private async Task<(LocalDirectoryRuntimeRepository Repository, RecordingDataSource DataSource,
        List<RtEntityId> Origins)> CreateZonesWithSensorsAsync()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        var dataSource = new RecordingDataSource(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
            fixture.GetRtRepositorySerializer());
        var repository = new LocalDirectoryRuntimeRepository(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
            dataSource, fixture.GetBulkRtMutation());

        List<EntityUpdateInfo<RtEntity>> entityUpdateInfos = [];
        List<AssociationUpdateInfo> associationUpdateInfos = [];
        var district = await repository.CreateTransientRtEntityAsync<RtDistrict>();
        district.Designation = "PagingDistrict";
        entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(district));

        var zones = new List<RtZone>();
        var sensorNumber = 0;
        foreach (var sensorCount in new[] { 5, 2, 0 })
        {
            var zone = await repository.CreateTransientRtEntityAsync<RtZone>();
            zone.Designation = $"PagingZone{zones.Count}";
            entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(zone));
            associationUpdateInfos.Add(new AssociationUpdateInfo(zone.ToRtEntityId(), district.ToRtEntityId(),
                SystemCkIds.RtCkParentChildRoleId, AssociationModOptionsDto.Create));
            zones.Add(zone);

            for (var i = 0; i < sensorCount; i++)
            {
                var sensor = await repository.CreateTransientRtEntityAsync<RtSensor>();
                sensor.Designation = $"PagingSensor{sensorNumber++}";
                sensor.ConnectionState = RtConnectionStateEnum.NotConnected;
                entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(sensor));
                associationUpdateInfos.Add(new AssociationUpdateInfo(sensor.ToRtEntityId(), zone.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId, AssociationModOptionsDto.Create));
            }
        }

        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(new LocalSession(), entityUpdateInfos, associationUpdateInfos,
            operationResult);
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());
        dataSource.Calls.Clear();

        return (repository, dataSource,
            zones.Select(z => z.ToRtEntityId()).Append(district.ToRtEntityId()).ToList());
    }

    private sealed record RecordedCall(RtAssociationParentKey ParentKey, IReadOnlyDictionary<OctoObjectId, int> Limits,
        IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage> Returned);

    // The local data source that records what the paged item form asks it for and what it returns.
    private sealed class RecordingDataSource(string tenantId, string repositoryPath,
        ICkCacheService ckCacheService, IRtRepositorySerializer serializer)
        : LocalRepositoryDataSource(tenantId, repositoryPath, ckCacheService, serializer)
    {
        public List<RecordedCall> Calls { get; } = [];

        // A misbehaving override: returns every matching record of every parent, whatever limit it is asked for.
        public bool IgnoreLimits { get; set; }

        protected override async Task<IReadOnlyDictionary<OctoObjectId, RtAssociationParentPage>>
            GetRtAssociationParentPagesAsync(IOctoSession session, Expression<Func<RtAssociation, bool>> filter,
                RtAssociationParentKey parentKey, IReadOnlyDictionary<OctoObjectId, int> limits)
        {
            var asked = IgnoreLimits ? limits.ToDictionary(kvp => kvp.Key, _ => int.MaxValue) : limits;
            var returned = await base.GetRtAssociationParentPagesAsync(session, filter, parentKey, asked);
            Calls.Add(new RecordedCall(parentKey, limits, returned));
            return returned;
        }
    }
}
