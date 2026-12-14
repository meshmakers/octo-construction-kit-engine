using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Local;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Repositories.Local;
using Meshmakers.Octo.Runtime.Engine.SystemTests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.SystemTests.Repositories.LocalDirectoryRepository;

/// <summary>
///     Contract on the local directory repository: what happens to the associations of an entity deleted
///     through <c>ApplyChangesAsync</c> with <see cref="DeleteStrategies.Archive" /> or <see cref="DeleteStrategies.Erase" />.
///     Archive keeps the entity with <see cref="RtState.Archived" /> and removes its associations; Erase removes both.
///     Reads use the non-pair path (<c>GetRtAssociationsAsync(session, RtEntityId, options)</c>), not the pair overload
///     that ignores includeArchived.
/// </summary>
public class ArchiveDeleteAssociationsTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    private async Task<LocalDirectoryRuntimeRepository> CreateRepositoryAsync() =>
        (await CreateRepositoryWithDataSourceAsync()).repository;

    private async Task<(LocalDirectoryRuntimeRepository repository, LocalRepositoryDataSource dataSource)>
        CreateRepositoryWithDataSourceAsync()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        var dataSource = new LocalRepositoryDataSource(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
            fixture.GetRtRepositorySerializer());
        return (new LocalDirectoryRuntimeRepository(
            fixture.TenantId,
            fixture.RepositoryPath,
            ckCacheService,
            dataSource,
            fixture.GetBulkRtMutation()), dataSource);
    }

    private static async Task<(RtOcean origin, RtOcean target)> SeedAsync(LocalDirectoryRuntimeRepository repository,
        string name)
    {
        var origin = await repository.CreateTransientRtEntityAsync<RtOcean>();
        origin.Designation = $"{name}_Origin";
        await repository.InsertOneRtEntityAsync(new LocalSession(), origin);
        var target = await repository.CreateTransientRtEntityAsync<RtOcean>();
        target.Designation = $"{name}_Target";
        await repository.InsertOneRtEntityAsync(new LocalSession(), target);

        var result = new OperationResult();
        await repository.ApplyChangesAsync(new LocalSession(), [],
        [
            new AssociationUpdateInfo(origin.ToRtEntityId(), target.ToRtEntityId(), SystemCkIds.RtCkRelatedRoleId,
                AssociationModOptionsDto.Create)
        ], result);
        Assert.False(result.HasErrors);
        Assert.Equal(1, await CountAsync(repository, target.ToRtEntityId(), GraphDirections.Inbound, false));
        return (origin, target);
    }

    private static async Task<int> CountAsync(LocalDirectoryRuntimeRepository repository, RtEntityId entity,
        GraphDirections direction, bool includeArchived)
    {
        var options = RtAssociationExtendedQueryOptions.Create(direction, SystemCkIds.RtCkRelatedRoleId);
        if (includeArchived)
        {
            options = (RtAssociationExtendedQueryOptions)options.Global(true);
        }

        var edges = await repository.GetRtAssociationsAsync(new LocalSession(), entity, options);
        return edges.Items.Count();
    }

    private static async Task DeleteAsync(LocalDirectoryRuntimeRepository repository, RtEntityId entity,
        DeleteStrategies strategy)
    {
        var result = new OperationResult();
        await repository.ApplyChangesAsync(new LocalSession(), [EntityUpdateInfo<RtEntity>.CreateDelete(entity)], [],
            new DeleteOptions { Strategy = strategy }, result);
        Assert.False(result.HasErrors);
    }

    [Fact]
    public async Task ArchiveDeleteOfOrigin_ArchivesEntityAndRemovesAssociationRecord()
    {
        var repository = await CreateRepositoryAsync();
        var (origin, target) = await SeedAsync(repository, "ArchiveDelete_ArchiveOrigin");

        await DeleteAsync(repository, origin.ToRtEntityId(), DeleteStrategies.Archive);

        var archivedOrigin = await repository.GetRtEntityByRtIdAsync<RtOcean>(new LocalSession(), origin.RtId);
        Assert.NotNull(archivedOrigin);
        Assert.Equal(RtState.Archived, archivedOrigin.RtState);

        var outbound = await CountAsync(repository, origin.ToRtEntityId(), GraphDirections.Outbound, true);
        var inbound = await CountAsync(repository, target.ToRtEntityId(), GraphDirections.Inbound, true);
        Assert.True(outbound == 0 && inbound == 0,
            $"local archive/origin: outbound(includeArchived)={outbound}, inbound(includeArchived)={inbound}");
    }

    [Fact]
    public async Task EraseDeleteOfOrigin_RemovesEntityAndAssociationRecord()
    {
        var repository = await CreateRepositoryAsync();
        var (origin, target) = await SeedAsync(repository, "ArchiveDelete_EraseOrigin");

        await DeleteAsync(repository, origin.ToRtEntityId(), DeleteStrategies.Erase);

        Assert.Null(await repository.GetRtEntityByRtIdAsync<RtOcean>(new LocalSession(), origin.RtId));
        var inbound = await CountAsync(repository, target.ToRtEntityId(), GraphDirections.Inbound, true);
        Assert.True(inbound == 0, $"local erase/origin: inbound(includeArchived)={inbound}");
    }

    /// <summary>
    ///     AB#10866: an association another writer stores after the graph rule engine read the associations of the
    ///     deleted entity is not in the rule engine's delete list. The delete still removes it (it used to be archived
    ///     before the archive update was dropped, and would otherwise stay active and point at the deleted entity).
    ///     The late edge is written in <see cref="BulkRtMutationOptions.BeforeApplyAsync" />, which runs after the
    ///     rule engines and before any write: deterministic, no timing.
    /// </summary>
    [Theory]
    [InlineData(DeleteStrategies.Archive, true)]
    [InlineData(DeleteStrategies.Archive, false)]
    [InlineData(DeleteStrategies.Erase, true)]
    [InlineData(DeleteStrategies.Erase, false)]
    public async Task Delete_RemovesAnAssociationWrittenAfterTheRuleEngineRead(DeleteStrategies strategy,
        bool deletedIsOrigin)
    {
        var (repository, dataSource) = await CreateRepositoryWithDataSourceAsync();
        var name = $"ArchiveDelete_Late_{strategy}_{(deletedIsOrigin ? "Origin" : "Target")}";
        var (origin, target) = await SeedAsync(repository, name);
        var other = await repository.CreateTransientRtEntityAsync<RtOcean>();
        other.Designation = $"{name}_Other";
        await repository.InsertOneRtEntityAsync(new LocalSession(), other);

        var deleted = deletedIsOrigin ? origin.ToRtEntityId() : target.ToRtEntityId();
        var lateEdge = deletedIsOrigin
            ? dataSource.CreateTransientRtAssociation(deleted, SystemCkIds.RtCkRelatedRoleId, other.ToRtEntityId())
            : dataSource.CreateTransientRtAssociation(other.ToRtEntityId(), SystemCkIds.RtCkRelatedRoleId, deleted);
        var lateEdgeDirection = deletedIsOrigin ? GraphDirections.Inbound : GraphDirections.Outbound;
        var lateEdgeWritten = 0;

        var options = new BulkRtMutationOptions
        {
            DeleteStrategy = strategy,
            BeforeApplyAsync = async () =>
            {
                await dataSource.RtAssociations.InsertManyAsync(new LocalSession(), [lateEdge]);
                lateEdgeWritten = await CountAsync(repository, other.ToRtEntityId(), lateEdgeDirection, true);
            }
        };
        await fixture.GetBulkRtMutation().ApplyChangesAsync(new LocalSession(), dataSource,
            await fixture.GetCacheServiceAsync(), [EntityUpdateInfo<RtEntity>.CreateDelete(deleted)], [], options);

        Assert.Equal(1, lateEdgeWritten);
        var lateEdgeLeft = await CountAsync(repository, other.ToRtEntityId(), lateEdgeDirection, true);
        var collectedEdgeLeft = deletedIsOrigin
            ? await CountAsync(repository, target.ToRtEntityId(), GraphDirections.Inbound, true)
            : await CountAsync(repository, origin.ToRtEntityId(), GraphDirections.Outbound, true);
        Assert.True(lateEdgeLeft == 0 && collectedEdgeLeft == 0,
            $"local {strategy}: late edge left (includeArchived)={lateEdgeLeft}, " +
            $"collected edge left (includeArchived)={collectedEdgeLeft}");
    }
}
