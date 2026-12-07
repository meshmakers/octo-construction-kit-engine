using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Local;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Repositories.Local;
using Meshmakers.Octo.Runtime.Engine.SystemTests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.SystemTests.Repositories.LocalDirectoryRepository;

/// <summary>
///     The association records of several origins in the count-only form (take 0): every origin gets the total the item
///     path reports for it, and no record. Inbound, outbound and both directions, with and without a role filter.
/// </summary>
public class AssociationsCountOnlyTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    [Theory]
    [InlineData(GraphDirections.Inbound, true)]
    [InlineData(GraphDirections.Inbound, false)]
    [InlineData(GraphDirections.Outbound, true)]
    [InlineData(GraphDirections.Any, false)]
    public async Task TakeZero_GivesEveryOriginTheTotalOfTheItemPath_AndNoRecord(GraphDirections direction,
        bool withRole)
    {
        var (repository, origins) = await CreateZonesWithSensorsAsync();
        var roleId = withRole ? SystemCkIds.RtCkParentChildRoleId : null;

        var items = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(direction, roleId));
        var countOnly = await repository.GetRtAssociationsAsync(new LocalSession(), origins,
            RtAssociationExtendedQueryOptions.Create(direction, roleId, take: 0));

        foreach (var origin in origins)
        {
            Assert.Equal(items[origin].TotalCount, countOnly[origin].TotalCount);
            Assert.Equal(items[origin].Items.Count(), (int)items[origin].TotalCount);
            Assert.Empty(countOnly[origin].Items);
        }

        if (direction != GraphDirections.Outbound)
        {
            // The zones are targets of their sensors: 3 and 1, the zone without sensors 0.
            Assert.Equal([3L, 1L, 0L], origins.Take(3).Select(o => countOnly[o].TotalCount));
        }
    }

    // Three zones (3, 1 and 0 sensors) and the sensors as further origins, all new in the shared repository.
    private async Task<(LocalDirectoryRuntimeRepository Repository, List<RtEntityId> Origins)> CreateZonesWithSensorsAsync()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        var repository = new LocalDirectoryRuntimeRepository(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
            new LocalRepositoryDataSource(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
                fixture.GetRtRepositorySerializer()),
            fixture.GetBulkRtMutation());

        List<EntityUpdateInfo<RtEntity>> entityUpdateInfos = [];
        List<AssociationUpdateInfo> associationUpdateInfos = [];
        var zones = new List<RtZone>();
        var sensors = new List<RtSensor>();
        foreach (var sensorCount in new[] { 3, 1, 0 })
        {
            var zone = await repository.CreateTransientRtEntityAsync<RtZone>();
            zone.Designation = $"CountOnlyZone{zones.Count}";
            entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(zone));
            zones.Add(zone);

            for (var i = 0; i < sensorCount; i++)
            {
                var sensor = await repository.CreateTransientRtEntityAsync<RtSensor>();
                sensor.Designation = $"CountOnlySensor{sensors.Count}";
                sensor.ConnectionState = RtConnectionStateEnum.NotConnected;
                entityUpdateInfos.Add(EntityUpdateInfo<RtEntity>.CreateInsert(sensor));
                associationUpdateInfos.Add(new AssociationUpdateInfo(sensor.ToRtEntityId(), zone.ToRtEntityId(),
                    SystemCkIds.RtCkParentChildRoleId, AssociationModOptionsDto.Create));
                sensors.Add(sensor);
            }
        }

        var operationResult = new OperationResult();
        await repository.ApplyChangesAsync(new LocalSession(), entityUpdateInfos, associationUpdateInfos,
            operationResult);
        Assert.False(operationResult.HasErrors, operationResult.GetMessages());

        return (repository, zones.Select(z => z.ToRtEntityId()).Concat(sensors.Select(s => s.ToRtEntityId())).ToList());
    }
}
