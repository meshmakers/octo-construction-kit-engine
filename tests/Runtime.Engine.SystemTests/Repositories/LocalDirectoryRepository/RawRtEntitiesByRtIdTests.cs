using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Local;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Local;
using Meshmakers.Octo.Runtime.Engine.SystemTests.Fixtures;
using TestCkModel.Generated.Test.v1;

namespace Meshmakers.Octo.Runtime.Engine.SystemTests.Repositories.LocalDirectoryRepository;

/// <summary>
///     <see cref="RuntimeRepositoryBase.GetRawRtEntitiesByRtIdAsync" /> against a real data source (AB#10108): the import
///     write check relies on it returning every stored document of the ids in the collection a write of the type would
///     replace, whatever its state, and leaving out ids without a document. The local directory data source keeps one
///     file per CK type, so its collection of a type is that file (MongoDB: the collection root's collection, where the
///     read has no type or state filter either, MongoDbDataSourceCollection.DocumentsAsync).
/// </summary>
public class RawRtEntitiesByRtIdTests(CacheServiceFixture fixture) : IClassFixture<CacheServiceFixture>
{
    private async Task<LocalDirectoryRuntimeRepository> CreateRepositoryAsync()
    {
        var ckCacheService = await fixture.GetCacheServiceAsync();
        return new LocalDirectoryRuntimeRepository(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
            new LocalRepositoryDataSource(fixture.TenantId, fixture.RepositoryPath, ckCacheService,
                fixture.GetRtRepositorySerializer()),
            fixture.GetBulkRtMutation());
    }

    [Fact]
    public async Task ReturnsActiveAndArchivedRecords_LeavesOutUnknownIds()
    {
        var repository = await CreateRepositoryAsync();
        var active = await repository.CreateTransientRtEntityAsync<RtOcean>();
        active.Designation = "Raw_Active";
        await repository.InsertOneRtEntityAsync(new LocalSession(), active);
        var archived = await repository.CreateTransientRtEntityAsync<RtOcean>();
        archived.Designation = "Raw_Archived";
        archived.RtState = RtState.Archived;
        await repository.InsertOneRtEntityAsync(new LocalSession(), archived);
        var unknown = OctoObjectId.GenerateNewId();

        var stored = await repository.GetRawRtEntitiesByRtIdAsync(new LocalSession(), active.CkTypeId!,
            [active.RtId, archived.RtId, unknown]);

        Assert.Equal(2, stored.Count);
        Assert.Contains(stored, e => e.RtId == active.RtId && e.CkTypeId == active.CkTypeId);
        Assert.Contains(stored, e => e.RtId == archived.RtId && e.RtState == RtState.Archived);
        Assert.DoesNotContain(stored, e => e.RtId == unknown);
    }

    [Fact]
    public async Task LocalDataSource_ReadsTheFileOfTheType_WhichAWriteOfTheTypeAlsoReplaces()
    {
        // A record of another type of the same collection root lives in its own file locally: a write through Ocean
        // never replaces it, and the raw read of Ocean does not return it.
        var repository = await CreateRepositoryAsync();
        var continent = await repository.CreateTransientRtEntityAsync<RtContinent>();
        continent.Designation = "Raw_Continent";
        await repository.InsertOneRtEntityAsync(new LocalSession(), continent);
        var oceanTypeId = (await repository.CreateTransientRtEntityAsync<RtOcean>()).CkTypeId!;

        var stored = await repository.GetRawRtEntitiesByRtIdAsync(new LocalSession(), oceanTypeId, [continent.RtId]);

        Assert.Empty(stored);
    }

    [Fact]
    public async Task NoIds_ReadsNothing()
    {
        var repository = await CreateRepositoryAsync();

        var stored = await repository.GetRawRtEntitiesByRtIdAsync(new LocalSession(),
            (await repository.CreateTransientRtEntityAsync<RtOcean>()).CkTypeId!, []);

        Assert.Empty(stored);
    }
}
