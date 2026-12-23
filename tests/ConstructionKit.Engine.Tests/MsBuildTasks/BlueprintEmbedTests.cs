using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.MsBuildTasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace ConstructionKit.Engine.Tests.MsBuildTasks;

/// <summary>The manifest check of the <see cref="BlueprintEmbed" /> MSBuild task.</summary>
public sealed class BlueprintEmbedTests : IDisposable
{
    private const string Manifest = "blueprintId: Sample-1.0.0\ndescription: a sample\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "blueprint-embed-tests-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _errors = [];

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void Execute_ValidManifest_EmbedsTheBlueprint()
    {
        Assert.True(Execute(Manifest));
        Assert.Empty(_errors);
        Assert.True(File.Exists(Path.Combine(_root, "cache.json")));
    }

    [Fact]
    public void Execute_ManifestOutsideTheYamlBounds_ReportsErrorAndReturnsFalse()
    {
        Assert.False(Execute(Manifest + "probe: [*a, &a 1]\n"));
        Assert.Contains("alias", Assert.Single(_errors));
        Assert.False(File.Exists(Path.Combine(_root, "cache.json")));
    }

    private bool Execute(string manifest)
    {
        var folder = Path.Combine(_root, "Blueprints");
        Directory.CreateDirectory(Path.Combine(folder, "Sample"));
        File.WriteAllText(Path.Combine(folder, "Sample", "blueprint.yaml"), manifest);
        var engine = A.Fake<IBuildEngine>();
        A.CallTo(() => engine.LogErrorEvent(A<BuildErrorEventArgs>._))
            .Invokes(call => _errors.Add(call.GetArgument<BuildErrorEventArgs>(0)!.Message!));

        return new BlueprintEmbed
        {
            BuildEngine = engine,
            BlueprintFolders = [new TaskItem(folder)],
            RootNamespace = "Test",
            CacheFilePath = Path.Combine(_root, "cache.json")
        }.Execute();
    }
}
