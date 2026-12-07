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
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
/// AB#6550 - the host's <see cref="IBlueprintSeedGuard" /> judges the seed of every blueprint an install imports (the
/// root and every transitive dependency) and the target seed of an update, before anything is written. A refusal
/// (message 57) or a failing guard (message 56) stops the operation; nothing is installed, imported or recorded.
/// </summary>
public class BlueprintServiceSeedGuardTests
{
    private const string TenantId = "tenant-a";
    private static readonly BlueprintId App = new("App-1.0.0");
    private static readonly BlueprintId AppV2 = new("App-1.1.0");
    private static readonly BlueprintId Base = new("AppBase-1.0.0");
    private static readonly RtCkId<CkTypeId> GrantType = new("System.Communication/PipelineRoleGrant");

    private readonly IBlueprintCatalogManager _catalog = A.Fake<IBlueprintCatalogManager>();
    private readonly ITenantBlueprintHistory _history = A.Fake<ITenantBlueprintHistory>();
    private readonly IRuntimeRepositoryProvider _repositoryProvider = A.Fake<IRuntimeRepositoryProvider>();
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly IImportRtModelCommand _import = A.Fake<IImportRtModelCommand>();
    private readonly IRtYamlSerializer _serializer = A.Fake<IRtYamlSerializer>();
    private readonly IBlueprintDependencyResolver _resolver = A.Fake<IBlueprintDependencyResolver>();
    private readonly ITenantBlueprintInstallations _installations = A.Fake<ITenantBlueprintInstallations>();
    private readonly ICkModelUpgradeService _upgrade = A.Fake<ICkModelUpgradeService>();
    private readonly IBlueprintSeedGuard _guard = A.Fake<IBlueprintSeedGuard>();
    private readonly List<BlueprintSeedGuardContext> _judged = [];

    public BlueprintServiceSeedGuardTests()
    {
        A.CallTo(() => _catalog.IsExistingAsync(A<BlueprintId>._, A<object?>._)).Returns(true);
        A.CallTo(() => _catalog.GetAsync(A<BlueprintId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .ReturnsLazily((BlueprintId id, OperationResult _, object? _, CancellationToken? _) => Task.FromResult(Meta(id)));
        A.CallTo(() => _catalog.TryOpenBlueprintFileAsync(A<BlueprintId>._, A<string>._, A<object?>._, A<CancellationToken>._))
            .ReturnsLazily(() => Task.FromResult<Stream?>(new MemoryStream()));
        A.CallTo(() => _serializer.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .ReturnsLazily((Stream _, string location, OperationResult _) =>
                Task.FromResult(BuildSeed(location[..location.IndexOf('/')])));
        A.CallTo(() => _repositoryProvider.GetRepositoryAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IRuntimeRepository?>(_repository));
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(() => Task.FromResult(EmptyResultSet()));
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily(() => Task.FromResult(EmptyResultSet()));
        A.CallTo(() => _upgrade.UpgradeModelsAsync(A<string>._, A<IEnumerable<CkModelIdVersionRange>>._,
                A<CkMigrationOptions?>._, A<IReadOnlyDictionary<string, string>?>._, A<CancellationToken>._))
            .Returns(Task.FromResult(new CkModelUpgradeResult { Success = true }));
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(null));
        GivenGuardAllows();
    }

    private static IResultSet<RtEntity> EmptyResultSet()
    {
        var set = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => set.Items).Returns(new List<RtEntity>());
        return set;
    }

    private BlueprintService CreateService(bool withGuard = true) => new(
        A.Fake<ICkCacheService>(), _catalog, _history, A.Fake<IBlueprintMigrationExecutor>(),
        A.Fake<IBlueprintMigrationParser>(), _upgrade, _repositoryProvider, () => _import, _serializer,
        A.Fake<IBlueprintNotifications>(), _resolver, _installations, A.Fake<IBlueprintVariableProvider>(),
        NullLogger<BlueprintService>.Instance, null, null, null, withGuard ? [_guard] : null);

    private static BlueprintMetaRootDto Meta(BlueprintId id) => new()
    {
        BlueprintId = id,
        SeedDataPath = "seed.yaml",
        CkModelDependencies = [new CkModelIdVersionRange("Basic-[2.5,3.0)")]
    };

    private static RtModelRootTcDto BuildSeed(string blueprint) => new()
    {
        Entities =
        {
            new RtEntityTcDto
            {
                RtId = new OctoObjectId("6a0e000000000000000d0001"),
                CkTypeId = GrantType,
                RtWellKnownName = $"grant-of-{blueprint}"
            }
        }
    };

    private void GivenResolution(BlueprintId root, params BlueprintId[] dependencies) =>
        A.CallTo(() => _resolver.ResolveAsync(root, A<CancellationToken>._))
            .Returns(new BlueprintResolutionResult
            {
                RootBlueprintId = root,
                Success = true,
                InstallOrder = [.. dependencies.Select(Meta), Meta(root)],
                Conflicts = [],
                DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
            });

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
                LastUpdatedAt = DateTime.UtcNow
            }));
    }

    private void GivenGuardAllows() =>
        A.CallTo(() => _guard.EvaluateAsync(A<BlueprintSeedGuardContext>._, A<CancellationToken>._))
            .ReturnsLazily((BlueprintSeedGuardContext context, CancellationToken _) =>
            {
                _judged.Add(context);
                return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>([]);
            });

    private void GivenGuardRefuses(BlueprintId refused) =>
        A.CallTo(() => _guard.EvaluateAsync(A<BlueprintSeedGuardContext>._, A<CancellationToken>._))
            .ReturnsLazily((BlueprintSeedGuardContext context, CancellationToken _) =>
            {
                _judged.Add(context);
                IReadOnlyList<BlueprintSeedGuardRefusal> refusals = context.BlueprintId.Equals(refused)
                    ?
                    [
                        new BlueprintSeedGuardRefusal
                        {
                            BlueprintId = context.BlueprintId.FullName, CkTypeId = GrantType.ToString(),
                            EntityKey = $"grant-of-{context.BlueprintId.FullName}",
                            Reason = "UserManagementRequired", Message = "needs UserManagement"
                        }
                    ]
                    : [];
                return Task.FromResult(refusals);
            });

    private void AssertNothingWritten()
    {
        A.CallTo(() => _repositoryProvider.EnsureCkModelInstalledAsync(A<string>._, A<CkModelId>._,
            A<OperationResult>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _import.ImportModelAsync(A<IRuntimeRepository>._, A<RtModelRootTcDto>._, A<ImportStrategy>._,
            A<CancellationToken?>._, A<RtImportBlankingPolicy>._,
            A<IReadOnlyCollection<RtImportBlankingConfirmation>?>._)).MustNotHaveHappened();
        A.CallTo(() => _installations.UpsertAsync(A<string>._, A<BlueprintInstallation>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _history.AddEntryAsync(A<string>._, A<TenantBlueprintInfo>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task Install_GuardRefusesTheRootSeed_FailsWithMessage57AndWritesNothing()
    {
        GivenResolution(App);
        GivenGuardRefuses(App);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var error = Assert.Single(result.OperationResult.Messages, m => m.MessageNumber == 57);
        Assert.Contains("needs UserManagement", error.MessageText);
        Assert.Contains("grant-of-App-1.0.0", error.MessageText);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Install_GuardRefusesATransitiveDependencySeed_FailsAndWritesNothing()
    {
        GivenResolution(App, Base);
        GivenGuardRefuses(Base);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.OperationResult.Messages, m => m.MessageNumber == 57 && m.MessageText.Contains("AppBase"));
        AssertNothingWritten();
    }

    [Fact]
    public async Task Install_GuardThrows_FailsClosedWithMessage56AndWritesNothing()
    {
        GivenResolution(App);
        A.CallTo(() => _guard.EvaluateAsync(A<BlueprintSeedGuardContext>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("no caller"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.OperationResult.Messages, m => m.MessageNumber == 56);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Install_GuardAllows_JudgesEveryImportedSeedWithItsStampAndProceeds()
    {
        GivenResolution(App, Base);

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal([Base, App], _judged.Select(c => c.BlueprintId));
        Assert.All(_judged, c =>
        {
            Assert.Equal(App, c.RequestedBlueprintId);
            Assert.Equal(BlueprintSeedGuardOperation.Install, c.Operation);
            var entity = Assert.Single(c.Entities);
            Assert.Contains(entity.Attributes, a => a.Id.ToString().EndsWith("RtBlueprintSource", StringComparison.Ordinal) &&
                                                    Equals(a.Value, c.BlueprintId.FullName));
        });
    }

    [Fact]
    public async Task Install_DependencyInstalledInTheSameVersion_IsNotJudged()
    {
        GivenResolution(App, Base);
        GivenInstalled(Base);

        await CreateService().ApplyBlueprintAsync(TenantId, App, false, TestContext.Current.CancellationToken);

        Assert.Equal([App], _judged.Select(c => c.BlueprintId));
    }

    [Fact]
    public async Task ForcedReApply_IsJudgedAsReApply()
    {
        GivenResolution(App);
        GivenInstalled(App);

        await CreateService().ApplyBlueprintAsync(TenantId, App, true, TestContext.Current.CancellationToken);

        var context = Assert.Single(_judged);
        Assert.Equal(BlueprintSeedGuardOperation.ReApply, context.Operation);
    }

    [Fact]
    public async Task Update_GuardRefusesTheTargetSeed_FailsAndWritesNothing()
    {
        GivenInstalled(App);
        GivenGuardRefuses(AppV2);

        var result = await CreateService().ApplyUpdateAsync(TenantId, AppV2, BlueprintUpdateMode.Merge,
            new BlueprintUpdateOptions(), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("needs UserManagement"));
        var context = Assert.Single(_judged);
        Assert.Equal(BlueprintSeedGuardOperation.Update, context.Operation);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Install_WithoutAHostGuard_IsUnchanged()
    {
        GivenResolution(App);

        var result = await CreateService(withGuard: false).ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess);
        Assert.Empty(_judged);
    }

    // ---------------------------------------------------------------- fail closed: seeds the guard cannot see

    private void GivenSeedFileMissing() =>
        A.CallTo(() => _catalog.TryOpenBlueprintFileAsync(A<BlueprintId>._, A<string>._, A<object?>._, A<CancellationToken>._))
            .ReturnsLazily(() => Task.FromResult<Stream?>(null));

    private void GivenSeedFileUnparsable() =>
        A.CallTo(() => _serializer.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .Throws(new InvalidOperationException("mapping values are not allowed here"));

    [Fact]
    public async Task Install_SeedFileMissing_FailsClosedWithMessage56WithoutAskingTheGuard()
    {
        // The guard cannot judge what it cannot see: a missing seed file must not pass as an empty seed.
        GivenResolution(App);
        GivenSeedFileMissing();

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var error = Assert.Single(result.OperationResult.Messages, m => m.MessageNumber == 56);
        Assert.Contains("App-1.0.0", error.MessageText);
        Assert.Empty(_judged);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Install_SeedFileUnparsable_FailsClosedWithMessage56WithoutAskingTheGuard()
    {
        GivenResolution(App, Base);
        GivenSeedFileUnparsable();

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.OperationResult.Messages, m => m.MessageNumber == 56 && m.MessageText.Contains("AppBase"));
        Assert.Empty(_judged);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_TargetSeedFileUnparsable_FailsClosedAndWritesNothing()
    {
        GivenInstalled(App);
        GivenSeedFileUnparsable();

        var result = await CreateService().ApplyUpdateAsync(TenantId, AppV2, BlueprintUpdateMode.Merge,
            new BlueprintUpdateOptions(), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, e => e.Contains("could not load the seed") && e.Contains("App-1.1.0"));
        Assert.Empty(_judged);
        AssertNothingWritten();
    }

    [Fact]
    public async Task Update_TargetNotInTheCatalog_FailsClosedAndWritesNothing()
    {
        GivenInstalled(App);
        A.CallTo(() => _catalog.GetAsync(AppV2, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .Returns(Task.FromResult<BlueprintMetaRootDto>(null!));

        var result = await CreateService().ApplyUpdateAsync(TenantId, AppV2, BlueprintUpdateMode.Merge,
            new BlueprintUpdateOptions(), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Empty(_judged);
        AssertNothingWritten();
    }

    // ---------------------------------------------------------------- which seeds are judged, and how

    [Fact]
    public async Task Install_OverAnotherInstalledVersion_IsJudgedAsReApply()
    {
        // App-0.9.0 is installed; installing App-1.0.0 without force imports the new seed over the old one.
        GivenResolution(App);
        GivenInstalled(new BlueprintId("App-0.9.0"));

        await CreateService().ApplyBlueprintAsync(TenantId, App, false, TestContext.Current.CancellationToken);

        var context = Assert.Single(_judged);
        Assert.Equal(App, context.BlueprintId);
        Assert.Equal(BlueprintSeedGuardOperation.ReApply, context.Operation);
    }

    [Fact]
    public async Task Install_RootAlreadyInstalledInTheSameVersionWithoutForce_IsNotJudged()
    {
        GivenResolution(App);
        GivenInstalled(App);

        await CreateService().ApplyBlueprintAsync(TenantId, App, false, TestContext.Current.CancellationToken);

        Assert.Empty(_judged);
    }

    [Fact]
    public async Task Install_KeptNewerDependency_IsNotJudged()
    {
        // The tenant runs AppBase-1.2.0, newer than the resolved AppBase-1.0.0 and inside every declared range: the
        // apply keeps it and imports no AppBase seed, so there is nothing for the guard to judge.
        GivenResolution(App, Base);
        GivenInstalled(new BlueprintId("AppBase-1.2.0"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        var context = Assert.Single(_judged);
        Assert.Equal(App, context.BlueprintId);
        Assert.Equal(BlueprintSeedGuardOperation.Install, context.Operation);
    }

    [Fact]
    public async Task ReadSeedEntities_SeedFileMissing_IsNullNotEmpty()
    {
        // null = "cannot tell" (the caller fails closed); [] would mean "the seed declares nothing".
        GivenSeedFileMissing();

        var entities = await CreateService().ReadSeedEntitiesAsync(TenantId, App, TestContext.Current.CancellationToken);

        Assert.Null(entities);
    }

    [Fact]
    public async Task ReadSeedEntities_SeedFileUnparsable_IsNullNotEmpty()
    {
        GivenSeedFileUnparsable();

        var entities = await CreateService().ReadSeedEntitiesAsync(TenantId, App, TestContext.Current.CancellationToken);

        Assert.Null(entities);
    }

    [Fact]
    public async Task ReadSeedEntities_ReturnsTheStampedSeedAndWritesNothing()
    {
        var entities = await CreateService().ReadSeedEntitiesAsync(TenantId, App, TestContext.Current.CancellationToken);

        var entity = Assert.Single(entities!);
        Assert.Equal("grant-of-App-1.0.0", entity.RtWellKnownName);
        Assert.Contains(entity.Attributes, a => a.Id.ToString().EndsWith("RtBlueprintSource", StringComparison.Ordinal) &&
                                                Equals(a.Value, App.FullName));
        AssertNothingWritten();
    }

    [Fact]
    public async Task ReadSeedEntities_UnknownBlueprint_IsNull()
    {
        A.CallTo(() => _catalog.GetAsync(A<BlueprintId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .Returns(Task.FromResult<BlueprintMetaRootDto>(null!));

        var entities = await CreateService().ReadSeedEntitiesAsync(TenantId, App, TestContext.Current.CancellationToken);

        Assert.Null(entities);
    }

    private void GivenGuardWarns() =>
        A.CallTo(() => _guard.EvaluateAsync(A<BlueprintSeedGuardContext>._, A<CancellationToken>._))
            .ReturnsLazily((BlueprintSeedGuardContext context, CancellationToken _) =>
            {
                _judged.Add(context);
                context.AddWarning(new BlueprintSeedGuardRefusal
                {
                    BlueprintId = context.BlueprintId.FullName, CkTypeId = GrantType.ToString(),
                    EntityKey = "listed-grant", Reason = "UnmatchedAdapterReference",
                    Message = "names adapter 'NoSuchAdapter' that matches no adapter"
                });
                return Task.FromResult<IReadOnlyList<BlueprintSeedGuardRefusal>>([]);
            });

    [Fact]
    public async Task Install_GuardWarns_SucceedsAndReportsTheWarningAsMessage58()
    {
        GivenResolution(App);
        GivenGuardWarns();

        var result = await CreateService().ApplyBlueprintAsync(TenantId, App, false,
            TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        var warning = Assert.Single(result.OperationResult.Messages, m => m.MessageNumber == 58);
        Assert.Equal(MessageLevel.Warning, warning.MessageLevel);
        Assert.Contains("NoSuchAdapter", warning.MessageText);
        Assert.Contains("UnmatchedAdapterReference", warning.MessageText);
    }

    [Fact]
    public async Task Update_GuardWarns_ReportsTheWarningInTheUpdateResult()
    {
        GivenInstalled(App);
        GivenGuardWarns();

        var result = await CreateService().ApplyUpdateAsync(TenantId, AppV2, BlueprintUpdateMode.Merge,
            new BlueprintUpdateOptions(), TestContext.Current.CancellationToken);

        Assert.Contains(result.Warnings, w => w.Contains("NoSuchAdapter") && w.Contains("UnmatchedAdapterReference"));
        Assert.DoesNotContain(result.Errors, e => e.Contains("NoSuchAdapter"));
    }
}
