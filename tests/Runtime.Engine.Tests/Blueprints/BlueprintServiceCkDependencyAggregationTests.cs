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
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
///     AB#11123: when several blueprints of one apply declare the same CK model, the apply works with the
///     intersection of their ranges (highest floor, lowest ceiling), whatever the install order. Before the fix the
///     first declaration in the install order won (<c>GroupBy(Name).First()</c>): installing
///     EnergyCommunity.EdaIntegration (<c>Basic.Energy-[2.2,3.0)</c>) on a tenant where its dependency
///     EnergyCommunity.Base (<c>Basic.Energy-[2.0,3.0)</c>) had installed Basic.Energy 2.0.0 asked for 2.0.0, never
///     lifted the model and failed in the seed import. Ranges that do not overlap stop the apply before anything is
///     installed.
/// </summary>
public class BlueprintServiceCkDependencyAggregationTests
{
    private const string TenantId = "tenant-a";
    private static readonly BlueprintId Base = new("EnergyCommunity.Base-3.9.0");
    private static readonly BlueprintId Root = new("EnergyCommunity.EdaIntegration-3.4.1");

    private readonly IBlueprintDependencyResolver _resolver = A.Fake<IBlueprintDependencyResolver>();
    private readonly ITenantBlueprintInstallations _installations = A.Fake<ITenantBlueprintInstallations>();
    private readonly IRuntimeRepositoryProvider _provider = A.Fake<IRuntimeRepositoryProvider>();
    private readonly ICkModelUpgradeService _upgrade = A.Fake<ICkModelUpgradeService>();

    private BlueprintService CreateService() => new(
        A.Fake<ICkCacheService>(), A.Fake<IBlueprintCatalogManager>(), A.Fake<ITenantBlueprintHistory>(),
        A.Fake<IBlueprintMigrationExecutor>(), A.Fake<IBlueprintMigrationParser>(), _upgrade, _provider,
        () => A.Fake<IImportRtModelCommand>(), A.Fake<IRtYamlSerializer>(), A.Fake<IBlueprintNotifications>(), _resolver,
        _installations, A.Fake<IBlueprintVariableProvider>(), NullLogger<BlueprintService>.Instance);

    private static BlueprintMetaRootDto Blueprint(BlueprintId id, params string[] ckDependencies) => new()
    {
        BlueprintId = id,
        CkModelDependencies = ckDependencies.Select(d => new CkModelIdVersionRange(d)).ToList()
    };

    private void Given(IReadOnlyDictionary<string, string> installedModels, params BlueprintMetaRootDto[] installOrder)
    {
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(null));
        A.CallTo(() => _upgrade.UpgradeModelsAsync(TenantId, A<IEnumerable<CkModelIdVersionRange>>._,
                A<CkMigrationOptions?>._, A<IReadOnlyDictionary<string, string>?>._, A<CancellationToken>._))
            .Returns(new CkModelUpgradeResult { Success = true });
        A.CallTo(() => _provider.GetSchemaVersionsAsync(TenantId, A<CancellationToken>._))
            .Returns(new Dictionary<string, string>(installedModels));
        A.CallTo(() => _resolver.ResolveAsync(Root, A<CancellationToken>._))
            .Returns(new BlueprintResolutionResult
            {
                RootBlueprintId = Root,
                Success = true,
                InstallOrder = installOrder.ToList(),
                Conflicts = [],
                DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
            });
    }

    private void AssertInstalled(string modelFullName) =>
        A.CallTo(() => _provider.EnsureCkModelInstalledAsync(TenantId,
                A<CkModelId>.That.Matches(m => m.FullName == modelFullName), A<OperationResult>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();

    /// <summary>
    ///     The shape of the real EnergyCommunity blueprints (Base 3.9.0 before EdaIntegration 3.4.x in the install
    ///     order): Basic.Energy must be asked for at the floor of EdaIntegration, 2.2.0, so that the installed 2.0.0 is
    ///     lifted. Red before the fix (it asked for 2.0.0).
    /// </summary>
    [Fact]
    public async Task Apply_DependencyDeclaresLowerFloorFirst_AsksForTheHighestFloor()
    {
        Given(new Dictionary<string, string> { ["Basic.Energy"] = "2.0.0", ["Locations.Austria"] = "1.0.0" },
            Blueprint(Base, "Basic.Energy-[2.0,3.0)", "Locations.Austria-[1.0,2.0)"),
            Blueprint(Root, "Basic.Energy-[2.2,3.0)", "Locations.Austria-[1.1,2.0)"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, Root, true, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        AssertInstalled("Basic.Energy-2.2.0");
        AssertInstalled("Locations.Austria-1.1.0");
        A.CallTo(() => _provider.EnsureCkModelInstalledAsync(TenantId,
                A<CkModelId>.That.Matches(m => m.FullName == "Basic.Energy-2.0.0"), A<OperationResult>._,
                A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    /// <summary>The result does not depend on the order in which the blueprints declare the model.</summary>
    [Fact]
    public async Task Apply_HigherFloorFirst_AsksForTheSameHighestFloor()
    {
        Given(new Dictionary<string, string> { ["Basic.Energy"] = "2.0.0" },
            Blueprint(Base, "Basic.Energy-[2.2,3.0)"),
            Blueprint(Root, "Basic.Energy-[2.0,3.0)"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, Root, true, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        AssertInstalled("Basic.Energy-2.2.0");
    }

    /// <summary>
    ///     The lowest ceiling of all declarations is the upper bound the installed version is judged against: a tenant
    ///     on 2.5.0 is outside <c>[2.0,2.5)</c> even though another blueprint allows up to 3.0.
    /// </summary>
    [Fact]
    public async Task Apply_InstalledAboveTheLowestCeiling_IsRefused()
    {
        Given(new Dictionary<string, string> { ["Basic.Energy"] = "2.5.0" },
            Blueprint(Base, "Basic.Energy-[2.0,3.0)"),
            Blueprint(Root, "Basic.Energy-[2.0,2.5)"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, Root, true, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        A.CallTo(() => _provider.EnsureCkModelInstalledAsync(A<string>._, A<CkModelId>._, A<OperationResult>._,
            A<CancellationToken>._)).MustNotHaveHappened();
    }

    /// <summary>
    ///     Ranges of one model that do not overlap (here two majors) stop the apply before anything is installed, with
    ///     an error that names the model, both ranges and the blueprints that declare them.
    /// </summary>
    [Fact]
    public async Task Apply_DisjointRanges_FailsBeforeAnythingIsInstalled()
    {
        Given(new Dictionary<string, string> { ["Basic.Energy"] = "1.5.0" },
            Blueprint(Base, "Basic.Energy-[1.0,2.0)"),
            Blueprint(Root, "Basic.Energy-[2.2,3.0)"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, Root, true, TestContext.Current.CancellationToken);

        Assert.False(result.IsSuccess);
        var error = Assert.Single(result.OperationResult.Messages, m => m.MessageLevel == MessageLevel.Error);
        // 76, not 73: 73-75 are the deferred seed association messages (AB#9651).
        Assert.Equal(76, error.MessageNumber);
        Assert.Contains("Basic.Energy", error.MessageText);
        Assert.Contains("[1.0,2.0)", error.MessageText);
        Assert.Contains("[2.2,3.0)", error.MessageText);
        Assert.Contains(Base.FullName, error.MessageText);
        Assert.Contains(Root.FullName, error.MessageText);
        A.CallTo(() => _provider.EnsureCkModelInstalledAsync(A<string>._, A<CkModelId>._, A<OperationResult>._,
            A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => _upgrade.UpgradeModelsAsync(A<string>._, A<IEnumerable<CkModelIdVersionRange>>._,
                A<CkMigrationOptions?>._, A<IReadOnlyDictionary<string, string>?>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => _installations.UpsertAsync(A<string>._, A<BlueprintInstallation>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    /// <summary>A tenant that already satisfies every declaration keeps its version (the floor is no target).</summary>
    [Fact]
    public async Task Apply_InstalledVersionSatisfiesAllRanges_AsksOnlyForTheFloor()
    {
        Given(new Dictionary<string, string> { ["Basic.Energy"] = "2.4.0" },
            Blueprint(Base, "Basic.Energy-[2.0,3.0)"),
            Blueprint(Root, "Basic.Energy-[2.2,3.0)"));

        var result = await CreateService().ApplyBlueprintAsync(TenantId, Root, true, TestContext.Current.CancellationToken);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        // The provider keeps a satisfying-or-newer installed version; the call happens once, for the floor.
        A.CallTo(() => _provider.EnsureCkModelInstalledAsync(TenantId, A<CkModelId>._, A<OperationResult>._,
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        AssertInstalled("Basic.Energy-2.2.0");
    }
}
