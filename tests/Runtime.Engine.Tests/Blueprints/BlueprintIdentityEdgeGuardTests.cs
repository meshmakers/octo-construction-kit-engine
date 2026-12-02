using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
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
///     A blueprint seed (install) or update whose identity-owned association edge (role assignment, membership, ...)
///     points at an entity that exists neither in the seed nor in the tenant is refused with message 175 before anything
///     is written, instead of dropping the edge silently (a client without its roles). Other edges with a missing end stay
///     deferred as before. The tests use self-made types; they depend on no System.Identity version.
/// </summary>
public class BlueprintIdentityEdgeGuardTests
{
    private const string TenantId = "tenant-a";
    private static readonly BlueprintId V1 = new("Agent-1.0.0");
    private static readonly BlueprintId V2 = new("Agent-2.0.0");
    private static readonly RtCkId<CkTypeId> ClientType = new("System.Identity-3.0.0/Client");
    private static readonly RtCkId<CkTypeId> RoleType = new("System.Identity-3.0.0/Role");
    private static readonly RtCkId<CkTypeId> PlainType = new("Test-1.0.0/Plain");
    private static readonly RtCkId<CkAssociationRoleId> AssignedRole = new("System.Identity/AssignedRole");
    private static readonly RtCkId<CkAssociationRoleId> PlainRole = new("Test/Uses");

    private readonly IBlueprintCatalogManager _catalog = A.Fake<IBlueprintCatalogManager>();
    private readonly ITenantBlueprintHistory _history = A.Fake<ITenantBlueprintHistory>();
    private readonly IRuntimeRepositoryProvider _repositoryProvider = A.Fake<IRuntimeRepositoryProvider>();
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly IImportRtModelCommand _import = A.Fake<IImportRtModelCommand>();
    private readonly IRtYamlSerializer _serializer = A.Fake<IRtYamlSerializer>();
    private readonly IBlueprintVariableProvider _variables = A.Fake<IBlueprintVariableProvider>();
    private readonly IBlueprintDependencyResolver _resolver = A.Fake<IBlueprintDependencyResolver>();
    private readonly ITenantBlueprintInstallations _installations = A.Fake<ITenantBlueprintInstallations>();
    private readonly ICkCacheService _ckCache = A.Fake<ICkCacheService>();

    private readonly Dictionary<string, RtModelRootTcDto> _seeds = [];
    private readonly List<RtEntity> _tenant = [];
    private readonly List<RtEntityTcDto> _imported = [];

    public BlueprintIdentityEdgeGuardTests()
    {
        A.CallTo(() => _catalog.IsExistingAsync(A<BlueprintId>._, A<object?>._)).Returns(true);
        A.CallTo(() => _catalog.GetAsync(A<BlueprintId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .ReturnsLazily((BlueprintId id, OperationResult _, object? _, CancellationToken? _) =>
                Task.FromResult(Meta(id)));
        A.CallTo(() => _catalog.TryOpenBlueprintFileAsync(A<BlueprintId>._, A<string>._, A<object?>._, A<CancellationToken>._))
            .ReturnsLazily(() => Task.FromResult<Stream?>(new MemoryStream()));
        A.CallTo(() => _serializer.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .ReturnsLazily((Stream _, string location, OperationResult _) =>
                Task.FromResult(_seeds[location[..location.IndexOf('/')]]));
        A.CallTo(() => _variables.GetVariablesAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()));
        A.CallTo(() => _repository.TenantId).Returns(TenantId);
        A.CallTo(() => _repositoryProvider.GetRepositoryAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IRuntimeRepository?>(_repository));
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions _, int? _, int? _) =>
                Result(_tenant.Where(e => e.CkTypeId!.Equals(type))));
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, IReadOnlyList<OctoObjectId> ids,
                RtEntityQueryOptions _, int? _, int? _) =>
                Result(_tenant.Where(e => e.CkTypeId!.Equals(type) && ids.Contains(e.RtId))));
        A.CallTo(() => _import.ImportModelAsync(A<IRuntimeRepository>._, A<RtModelRootTcDto>._,
                A<ImportStrategy>._, A<CancellationToken?>._, A<RtImportBlankingPolicy>._,
                A<IReadOnlyCollection<RtImportBlankingConfirmation>?>._))
            .Invokes((IRuntimeRepository _, RtModelRootTcDto root, ImportStrategy _, CancellationToken? _,
                RtImportBlankingPolicy _, IReadOnlyCollection<RtImportBlankingConfirmation>? _) =>
                _imported.AddRange(root.Entities))
            .Returns(Task.CompletedTask);
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(null));
    }

    private static Task<IResultSet<RtEntity>> Result(IEnumerable<RtEntity> items)
    {
        var set = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => set.Items).Returns(items.ToList());
        return Task.FromResult(set);
    }

    private BlueprintService CreateService() => new(
        _ckCache,
        _catalog,
        _history,
        A.Fake<IBlueprintMigrationExecutor>(),
        A.Fake<IBlueprintMigrationParser>(),
        A.Fake<ICkModelUpgradeService>(),
        _repositoryProvider,
        () => _import,
        _serializer,
        A.Fake<IBlueprintNotifications>(),
        _resolver,
        _installations,
        _variables,
        NullLogger<BlueprintService>.Instance);

    private static BlueprintMetaRootDto Meta(BlueprintId id) => new() { BlueprintId = id, SeedDataPath = "seed.yaml" };

    private static string Id(int n) => $"bb{n:x22}";

    private static RtEntityTcDto Entity(RtCkId<CkTypeId> type, int id, params (RtCkId<CkAssociationRoleId> Role,
        RtCkId<CkTypeId> TargetType, int TargetId)[] edges)
    {
        var entity = new RtEntityTcDto { RtId = new OctoObjectId(Id(id)), CkTypeId = type, RtWellKnownName = $"e{id}" };
        if (edges.Length > 0)
        {
            entity.Associations = edges.Select(e => new RtAssociationTcDto
            {
                RoleId = e.Role, TargetCkTypeId = e.TargetType, TargetRtId = new OctoObjectId(Id(e.TargetId))
            }).ToList();
        }

        return entity;
    }

    private void GivenSeed(BlueprintId id, params RtEntityTcDto[] entities) =>
        _seeds[id.FullName] = new RtModelRootTcDto { Entities = entities.ToList() };

    private void GivenResolution(BlueprintId root) =>
        A.CallTo(() => _resolver.ResolveAsync(root, A<CancellationToken>._))
            .Returns(new BlueprintResolutionResult
            {
                RootBlueprintId = root,
                Success = true,
                InstallOrder = [Meta(root)],
                Conflicts = [],
                DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
            });

    private void GivenTenantEntity(RtCkId<CkTypeId> type, int id, BlueprintId? source = null)
    {
        var attributes = new Dictionary<string, object?>();
        if (source != null)
        {
            attributes["RtBlueprintSource"] = source.FullName;
            attributes["RtBlueprintLocked"] = true;
        }

        _tenant.Add(new RtEntity(type, new OctoObjectId(Id(id)), attributes) { RtWellKnownName = $"e{id}" });
    }

    private void GivenInstalled(BlueprintId id)
    {
        A.CallTo(() => _history.GetCurrentByBlueprintNameAsync(TenantId, id.Name, A<CancellationToken>._))
            .Returns(Task.FromResult<TenantBlueprintInfo?>(new TenantBlueprintInfo
            {
                BlueprintId = id,
                AppliedAt = DateTime.UtcNow
            }));
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, id.Name, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(new BlueprintInstallation
            {
                BlueprintId = id,
                InstalledAt = DateTime.UtcNow,
                LastUpdatedAt = DateTime.UtcNow,
                IsDependency = false
            }));
    }

    // ---- install ----------------------------------------------------------------------------

    [Fact]
    public async Task Install_AssignedRoleToMissingRoles_FailsWith175_AndWritesNothing()
    {
        // The starter shape: a client whose two roles another blueprint (the identity bootstrap) seeds.
        GivenSeed(V1, Entity(ClientType, 1, (AssignedRole, RoleType, 10), (AssignedRole, RoleType, 11)));
        GivenResolution(V1);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V1, false, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Empty(_imported);
        A.CallTo(() => _installations.UpsertAsync(A<string>._, A<BlueprintInstallation>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _history.AddEntryAsync(A<string>._, A<TenantBlueprintInfo>._, A<CancellationToken>._))
            .MustNotHaveHappened();

        var refusals = result.OperationResult.Messages
            .Where(m => m.MessageNumber == BlueprintIdentityEdgeGuard.MessageNumber).ToList();
        Assert.Equal(2, refusals.Count);
        Assert.All(refusals, m =>
        {
            Assert.Equal(MessageLevel.Error, m.MessageLevel);
            Assert.Contains("System.Identity/AssignedRole", m.MessageText);
            Assert.Contains($"System.Identity-3.0.0/Client@{Id(1)}", m.MessageText);
        });
        Assert.Contains(refusals, m => m.MessageText.Contains($"System.Identity-3.0.0/Role@{Id(10)}"));
        Assert.Contains(refusals, m => m.MessageText.Contains($"System.Identity-3.0.0/Role@{Id(11)}"));
    }

    [Fact]
    public async Task Install_OnlyTheMissingRoleIsReported_WhenTheOtherExistsInTheTenant()
    {
        GivenTenantEntity(RoleType, 10);
        GivenSeed(V1, Entity(ClientType, 1, (AssignedRole, RoleType, 10), (AssignedRole, RoleType, 11)));
        GivenResolution(V1);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V1, false, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Empty(_imported);
        var refusal = Assert.Single(result.OperationResult.Messages,
            m => m.MessageNumber == BlueprintIdentityEdgeGuard.MessageNumber);
        Assert.Contains(Id(11), refusal.MessageText);
    }

    [Fact]
    public async Task Install_AssignedRoleToRolesStoredInTheTenant_Installs()
    {
        // The order the fix establishes: the identity bootstrap seeded the roles before the blueprint is applied.
        GivenTenantEntity(RoleType, 10);
        GivenTenantEntity(RoleType, 11);
        GivenSeed(V1, Entity(ClientType, 1, (AssignedRole, RoleType, 10), (AssignedRole, RoleType, 11)));
        GivenResolution(V1);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V1, false, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.Single(_imported);
    }

    [Fact]
    public async Task Install_AssignedRoleToARoleOfTheSameSeed_InstallsWithoutReadingTheTenant()
    {
        GivenSeed(V1, Entity(RoleType, 10), Entity(ClientType, 1, (AssignedRole, RoleType, 10)));
        GivenResolution(V1);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V1, false, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(2, _imported.Count);
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
            A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Install_NonIdentityEdgeToAMissingEntity_IsNotRefused()
    {
        // Other edges with a missing end are still imported (and deferred until both ends exist).
        GivenSeed(V1, Entity(PlainType, 1, (PlainRole, PlainType, 20)));
        GivenResolution(V1);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V1, false, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.DoesNotContain(result.OperationResult.Messages,
            m => m.MessageNumber == BlueprintIdentityEdgeGuard.MessageNumber);
        Assert.Single(_imported);
    }

    // ---- update -----------------------------------------------------------------------------

    [Fact]
    public async Task Update_AddingAnAssignedRoleToAMissingRole_IsRefusedAndNothingIsImported()
    {
        GivenInstalled(V1);
        GivenSeed(V1, Entity(ClientType, 1));
        GivenSeed(V2, Entity(ClientType, 1, (AssignedRole, RoleType, 12)));
        GivenTenantEntity(ClientType, 1, V1);

        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Empty(_imported);
        var error = Assert.Single(result.Errors, e => e.StartsWith("OCTO-CK175:", StringComparison.Ordinal));
        Assert.Contains($"System.Identity-3.0.0/Role@{Id(12)}", error);
    }
}
