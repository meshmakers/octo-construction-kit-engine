using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.Runtime.Engine.Tests.CkModels;

/// <summary>
///     The System model this build ships (the one every consumer resolves) restricts the writers of its registry types
///     with <c>writeAccess</c>. An engine older than <see cref="CkEngineVersion.WriteAccessMinEngineVersion" /> drops
///     that block and lets any caller write those types, so the shipped System must never stamp a lower
///     <c>minEngineVersion</c>. Consumer tests derive their expectation from this model and cannot catch a lowered value.
/// </summary>
public class SystemWriteAccessEngineFloorTests
{
    private static readonly Version FirstSystemWithWriteAccess = new(2, 11, 0);
    private static readonly Version FirstEngineEnforcingWriteAccess = new(3, 5, 71);

    private static async Task<CkCompiledModelRoot> LoadShippedSystemAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRuntimeEngine();
        services.AddCkModelSystemV2();
        await using var provider = services.BuildServiceProvider();

        var embeddedSystem = provider.GetServices<ICkEmbeddedModel>().Single(model => model.ModelId.Name == "System");
        var operationResult = new OperationResult();
        var compiledSystem = await embeddedSystem.GetCompiledModelRootAsync(operationResult);
        Assert.False(operationResult.HasErrors, string.Join(Environment.NewLine, operationResult.Messages));
        return compiledSystem;
    }

    private static string[] TypesWithWriteAccess(CkCompiledModelRoot model) =>
        (model.Types ?? []).Where(type => type.WriteAccess != null).Select(type => type.TypeId.Name).ToArray();

    [Fact]
    public async Task ShippedSystem_WithWriteAccessBlocks_StampsAtLeastTheWriteAccessEngineFloor()
    {
        var system = await LoadShippedSystemAsync();
        var restrictedTypes = TypesWithWriteAccess(system);

        Assert.True(new Version(system.ModelId.Version.ToString()) >= FirstSystemWithWriteAccess);
        Assert.Contains("Tenant", restrictedTypes);
        Assert.NotNull(system.MinEngineVersion);
        var stampedMinimum = Version.Parse(system.MinEngineVersion);
        Assert.True(stampedMinimum >= Version.Parse(CkEngineVersion.WriteAccessMinEngineVersion),
            $"System {system.ModelId} restricts writers of {string.Join(", ", restrictedTypes)} but stamps " +
            $"minEngineVersion {system.MinEngineVersion}, below {CkEngineVersion.WriteAccessMinEngineVersion}: " +
            "an older engine would ignore writeAccess and let any caller write these types.");
    }

    [Fact]
    public void WriteAccessEngineFloor_IsNeverBelowTheFirstEngineThatEnforcesWriteAccess()
    {
        Assert.True(Version.Parse(CkEngineVersion.WriteAccessMinEngineVersion) >= FirstEngineEnforcingWriteAccess,
            $"WriteAccessMinEngineVersion {CkEngineVersion.WriteAccessMinEngineVersion} is below " +
            $"{FirstEngineEnforcingWriteAccess}, the first engine release that enforces writeAccess.");
    }
}
