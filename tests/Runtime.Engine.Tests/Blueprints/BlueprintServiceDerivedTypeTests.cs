using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
/// AB#11340 - a query for a CK type also returns the entities of its derived types. A full update must not take those for
/// orphans of the base type, and no path may match them by a well-known name they only share with a base type entity.
/// </summary>
public partial class BlueprintServiceDerivedTypeTests
{
    private const string TenantId = "tenant-a";
    private static readonly BlueprintId V1 = new("Shop-1.0.0");
    private static readonly BlueprintId V2 = new("Shop-2.0.0");
    private static readonly RtCkId<CkTypeId> Node = new("Test/Node");
    private static readonly RtCkId<CkTypeId> Country = new("Test/Country");
    private static readonly RtCkId<CkTypeId> City = new("Test/City");
    /// <summary>A type of a collection of its own.</summary>
    private static readonly RtCkId<CkTypeId> Invoice = new("Test/Invoice");

    private sealed record Seed(RtCkId<CkTypeId> Type, int Id, string? Name, bool TenantOwned = false, int Value = 1);

    private readonly IBlueprintCatalogManager _catalog = A.Fake<IBlueprintCatalogManager>();
    private readonly ITenantBlueprintHistory _history = A.Fake<ITenantBlueprintHistory>();
    private readonly ITenantBlueprintInstallations _installations = A.Fake<ITenantBlueprintInstallations>();
    private readonly IRuntimeRepositoryProvider _repositoryProvider = A.Fake<IRuntimeRepositoryProvider>();
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly IImportRtModelCommand _import = A.Fake<IImportRtModelCommand>();
    private readonly IRtYamlSerializer _serializer = A.Fake<IRtYamlSerializer>();
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly Dictionary<string, Seed[]> _seeds = [];
    private readonly List<RtEntity> _tenant = [];
    private readonly List<(RtCkId<CkTypeId> Type, OctoObjectId Id)> _erased = [];
    private readonly List<OctoObjectId> _imported = [];
    private readonly IBlueprintDependencyResolver _resolver = A.Fake<IBlueprintDependencyResolver>();

    public BlueprintServiceDerivedTypeTests()
    {
        A.CallTo(() => _catalog.IsExistingAsync(A<BlueprintId>._, A<object?>._)).Returns(true);
        A.CallTo(() => _catalog.GetAsync(A<BlueprintId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .ReturnsLazily((BlueprintId id, OperationResult _, object? _, CancellationToken? _) =>
                Task.FromResult(new BlueprintMetaRootDto { BlueprintId = id, SeedDataPath = "seed.yaml" }));
        A.CallTo(() => _catalog.TryOpenBlueprintFileAsync(A<BlueprintId>._, A<string>._, A<object?>._, A<CancellationToken>._))
            .ReturnsLazily(() => Task.FromResult<Stream?>(new MemoryStream()));
        A.CallTo(() => _serializer.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .ReturnsLazily((Stream _, string location, OperationResult _) =>
                Task.FromResult(BuildSeed(_seeds[location[..location.IndexOf('/')]])));
        A.CallTo(() => _repositoryProvider.GetRepositoryAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IRuntimeRepository?>(_repository));
        // Like the MongoDB repository: the entities of the type and of every type derived from it.
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions _, int? _, int? _) =>
            {
                var set = A.Fake<IResultSet<RtEntity>>();
                A.CallTo(() => set.Items).Returns(_tenant.Where(t => IsA(t, type)).ToList());
                return Task.FromResult(set);
            });
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, IReadOnlyList<OctoObjectId> ids, RtEntityQueryOptions _,
                int? _, int? _) =>
            {
                var set = A.Fake<IResultSet<RtEntity>>();
                A.CallTo(() => set.Items).Returns(_tenant.Where(t => IsA(t, type) && ids.Contains(t.RtId)).ToList());
                return Task.FromResult(set);
            });
        A.CallTo(() => _repository.DeleteOneRtEntityByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<OctoObjectId>._, A<DeleteOptions>._))
            .Invokes((IOctoSession _, RtCkId<CkTypeId> type, OctoObjectId rtId, DeleteOptions _) => _erased.Add((type, rtId)));
        A.CallTo(() => _import.ImportModelAsync(A<IRuntimeRepository>._, A<RtModelRootTcDto>._, A<ImportStrategy>._,
                A<CancellationToken?>._, A<RtImportBlankingPolicy>._, A<IReadOnlyCollection<RtImportBlankingConfirmation>?>._))
            .Invokes((IRuntimeRepository _, RtModelRootTcDto root, ImportStrategy _, CancellationToken? _,
                RtImportBlankingPolicy _, IReadOnlyCollection<RtImportBlankingConfirmation>? _) =>
                _imported.AddRange(root.Entities.Select(e => e.RtId)));
        A.CallTo(() => _history.GetCurrentByBlueprintNameAsync(TenantId, V1.Name, A<CancellationToken>._))
            .Returns(Task.FromResult<TenantBlueprintInfo?>(new TenantBlueprintInfo { BlueprintId = V1, AppliedAt = DateTime.UtcNow }));
        var installation = new BlueprintInstallation
        {
            BlueprintId = V1, InstalledAt = DateTime.UtcNow, LastUpdatedAt = DateTime.UtcNow, IsDependency = false
        };
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(installation));
        A.CallTo(() => _installations.GetInstalledAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<BlueprintInstallation>>([installation]));

        GivenType(Node, isRoot: true);
        GivenType(Country, isRoot: false);
        GivenType(City, isRoot: false);
        GivenType(Invoice, isRoot: true);
    }

    private BlueprintService CreateService()
    {
        var variables = A.Fake<IBlueprintVariableProvider>();
        A.CallTo(() => variables.GetVariablesAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()));
        var upgrade = A.Fake<ICkModelUpgradeService>();
        A.CallTo(upgrade).WithReturnType<Task<CkModelUpgradeResult>>()
            .Returns(Task.FromResult(new CkModelUpgradeResult { Success = true }));
        return new BlueprintService(_cache, _catalog, _history, A.Fake<IBlueprintMigrationExecutor>(),
            A.Fake<IBlueprintMigrationParser>(), upgrade, _repositoryProvider, () => _import, _serializer,
            A.Fake<IBlueprintNotifications>(), _resolver, _installations, variables,
            NullLogger<BlueprintService>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static OctoObjectId Id(int number) => new($"6a11340000000000{number:x8}");

    private static bool IsA(RtEntity entity, RtCkId<CkTypeId> type) =>
        entity.CkTypeId!.Equals(type) || (type.Equals(Node) && !entity.CkTypeId.Equals(Invoice));

    private void GivenType(RtCkId<CkTypeId> type, bool isRoot)
    {
        var valueId = new CkId<CkAttributeId>("Test-1.0.0/Value");
        var value = new CkTypeAttributeGraph(valueId, new CkTypeAttributeDto { CkAttributeId = valueId, AttributeName = "Value" },
            new CkAttributeGraph(valueId, new CkAttributeDto { AttributeId = "Value", ValueType = AttributeValueTypesDto.Integer }));
        var id = new CkId<CkTypeId>($"Test-1.0.0/{type.ElementId.Name}");
        var node = new CkId<CkTypeId>("Test-1.0.0/Node");
        CkTypeGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, type, out ignored)).Returns(true).AssignsOutAndRefParameters(
            new CkTypeGraph(id, isAbstract: false, isFinal: false, isCollectionRoot: isRoot, baseTypes: [],
                derivedFromCkTypeId: isRoot ? null : node, definingCollectionRootCkTypeId: isRoot ? null : node,
                derivedTypes: [], definedAttributes: [], allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [valueId] = value },
                indexes: [], associations: new CkGraphDirectedAssociations([], new CkGraphAssociationInheritance(),
                    new CkGraphAssociationInheritance()), description: "test", enableChangeStreamPreAndPostImages: false));
    }

    private static RtModelRootTcDto BuildSeed(Seed[] seeds)
    {
        var root = new RtModelRootTcDto();
        foreach (var seed in seeds)
        {
            var entity = new RtEntityTcDto { RtId = Id(seed.Id), CkTypeId = seed.Type, RtWellKnownName = seed.Name, Attributes = [] };
            entity.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>("Test/Value"), Value = seed.Value });
            if (seed.TenantOwned)
            {
                entity.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>("System/RtBlueprintLocked"), Value = false });
            }

            root.Entities.Add(entity);
        }

        return root;
    }

    private void GivenTenant(RtCkId<CkTypeId> type, int id, string? name, bool locked = true, string? source = "Shop-1.0.0",
        int value = 1)
    {
        var attributes = new Dictionary<string, object?> { ["Value"] = value };
        if (source != null)
        {
            attributes["RtBlueprintSource"] = source;
            attributes["RtBlueprintLocked"] = locked;
        }

        _tenant.Add(new RtEntity(type, Id(id), attributes) { RtWellKnownName = name });
    }

    /// <summary>The preview and the update have to agree.</summary>
    private async Task<BlueprintUpdateResult> UpdateAsync(BlueprintUpdateMode mode, BlueprintUpdateOptions? options = null)
    {
        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, mode, Ct);
        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, mode, options, Ct);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        if (options == null)
        {
            Assert.Equal(_erased.Count, preview.EntitiesToDelete);
            Assert.Equal(_erased.Count, result.EntitiesDeleted);
        }

        return result;
    }

    [Theory]
    [InlineData(BlueprintUpdateMode.Safe)]
    [InlineData(BlueprintUpdateMode.Merge)]
    [InlineData(BlueprintUpdateMode.Full)]
    public async Task Update_KeepsEveryEntityOfTheSeed(BlueprintUpdateMode mode)
    {
        _seeds[V2.FullName] = [new(Node, 1, "world"), new(Country, 2, "austria"), new(City, 3, null)];
        GivenTenant(Node, 1, "world");
        GivenTenant(Country, 2, "austria");
        GivenTenant(City, 3, null);

        await UpdateAsync(mode);

        Assert.Empty(_erased);
    }

    [Fact]
    public async Task FullUpdate_DeletesWhatTheSeedDropped_OnceAndUnderItsStoredType()
    {
        _seeds[V2.FullName] = [new(Node, 1, "world"), new(Country, 2, "austria")];
        GivenTenant(Node, 1, "world");
        GivenTenant(Node, 10, "old-node");
        GivenTenant(Country, 2, "austria");
        GivenTenant(Country, 11, "old-country");
        GivenTenant(City, 12, "old-city"); // the new seed has no City any more

        await UpdateAsync(BlueprintUpdateMode.Full);

        Assert.Equal([(Node, Id(10)), (Country, Id(11)), (City, Id(12))], _erased.OrderBy(e => e.Id.ToString()));
    }

    [Fact]
    public async Task FullUpdate_LeavesEntitiesOfTheTenantAndOfOtherBlueprintsAlone()
    {
        _seeds[V2.FullName] = [new(Node, 1, "world"), new(Country, 2, "austria")];
        GivenTenant(Node, 20, "own-node", source: null);
        GivenTenant(Country, 21, "own-country", source: null);
        GivenTenant(Country, 22, "other", source: "Other-1.0.0");

        await UpdateAsync(BlueprintUpdateMode.Full);

        Assert.Empty(_erased);
    }

    [Fact]
    public async Task FullUpdate_UnlockedDerivedEntities_ConflictOnlyWhenTheSeedDroppedThem()
    {
        _seeds[V2.FullName] = [new(Node, 1, "world"), new(Country, 2, "austria")];
        GivenTenant(Country, 2, "austria", locked: false);
        GivenTenant(Country, 11, "old-country", locked: false);

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Full, Ct);

        var dropped = Assert.Single(preview.Conflicts, c => c.ConflictType == ConflictType.DeleteModified);
        Assert.Equal((Id(11).ToString(), Country.ToString()), (dropped.EntityId, dropped.EntityCkTypeId));
        await UpdateAsync(BlueprintUpdateMode.Full, new BlueprintUpdateOptions
        {
            ConflictResolutions = preview.Conflicts.ToDictionary(c => c.EntityId, _ => ConflictResolution.KeepBlueprint)
        });
        Assert.Equal([(Country, Id(11))], _erased);
    }

    /// <summary>The import writes the document with that rtId, so deleting it afterwards would lose the new entity.</summary>
    [Fact]
    public async Task FullUpdate_EntityWithANewNameOrAnotherTypeInTheSeed_IsNotDeleted()
    {
        _seeds[V2.FullName] = [new(Node, 1, "renamed"), new(Country, 2, "austria"), new(City, 3, "vienna")];
        GivenTenant(Node, 1, "world");
        GivenTenant(Node, 2, "austria");
        GivenTenant(Country, 3, "vienna");

        await UpdateAsync(BlueprintUpdateMode.Full);

        Assert.Empty(_erased);
        Assert.Equal([Id(1), Id(2), Id(3)], _imported.Order());
    }

    [Fact]
    public async Task FullUpdate_SameRtIdInAnotherCollection_DoesNotKeepADroppedEntity()
    {
        _seeds[V2.FullName] = [new(Invoice, 1, "bill"), new(Node, 2, "world")];
        GivenTenant(Invoice, 1, "bill");
        GivenTenant(Node, 1, "old-node");
        GivenTenant(Node, 2, "world");

        await UpdateAsync(BlueprintUpdateMode.Full);

        Assert.Equal([(Node, Id(1))], _erased);
    }

    [Fact]
    public async Task SameNameUnderBaseAndDerivedType_AreTwoEntities()
    {
        _seeds[V1.FullName] = [new(Country, 2, "same")];
        _seeds[V2.FullName] = [new(Node, 1, "same"), new(Country, 2, "same")];
        GivenTenant(Country, 2, "same");

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Full, Ct);

        Assert.Equal((1, 0, 0), (preview.EntitiesToAdd, preview.EntitiesToDelete, preview.Conflicts.Count));
    }

    [Fact]
    public async Task TenantOwnedSeedEntity_IsCreated_AlthoughADerivedEntityHasItsName()
    {
        _seeds[V1.FullName] = [];
        _seeds[V2.FullName] = [new(Node, 1, "same", TenantOwned: true)];
        GivenTenant(Country, 30, "same", source: null);

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        Assert.Equal(1, preview.EntitiesToAdd);
        Assert.Empty(preview.TenantOwnedSkipped);
    }

    [Fact]
    public async Task Uninstall_ErasesEachSeedEntityOnce_AndNoDerivedEntityThatOnlySharesAName()
    {
        _seeds[V1.FullName] = [new(Node, 1, "same"), new(Country, 2, "austria")];
        GivenTenant(Node, 1, "same");
        GivenTenant(Country, 2, "austria");
        GivenTenant(Country, 40, "same");

        var result = await CreateService().UninstallAsync(TenantId, V1.Name, cascade: false, Ct);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal([(Node, Id(1)), (Country, Id(2))], _erased.OrderBy(e => e.Id.ToString()));
    }
}
