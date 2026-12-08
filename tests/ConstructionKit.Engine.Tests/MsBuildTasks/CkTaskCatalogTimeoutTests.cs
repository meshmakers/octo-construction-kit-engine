using System.Collections;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.MsBuildTasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.MsBuildTasks;

/// <summary>
///     AB#9388: the REAL CkCompile and CkRestore tasks with the private catalog pointing at a server that accepts the
///     connection and never answers. Their time limit cancels the catalog refresh through its token, and the task fails
///     with the time-limit error instead of blocking (before the fix the request ran on after the limit).
/// </summary>
/// <remarks>
///     The time limit is reached only after the server accepted the refresh connection: a wall-clock limit
///     raced the task's start-up on a loaded machine and could end the task before the refresh reached the server.
///     Each instance names its own repository, so a catalog cache in the user profile written by another run (fresh
///     for 60 s) never replaces the refresh.
/// </remarks>
public sealed class CkTaskCatalogTimeoutTests : IDisposable
{
    private static readonly TimeSpan ShortTaskTimeout = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan Bounded = TimeSpan.FromSeconds(20);

    private readonly SilentTcpServer _server = new();
    private readonly CancellationTokenSource _timeLimit = new();
    private readonly string _repositoryName = "testrepo-" + Guid.NewGuid().ToString("N");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "CkTaskCatalogTimeoutTests", Guid.NewGuid().ToString());

    public CkTaskCatalogTimeoutTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "ConstructionKit"));
        File.WriteAllText(Path.Combine(_root, "ConstructionKit", "ckModel.yaml"),
            "modelId: \"TimeoutModel-1.0.0\"\ndescription: \"AB#9388\"\ndependencies:\n  - \"System-[2.0,3.0)\"\n");
        Directory.CreateDirectory(Path.Combine(_root, "catalog"));
    }

    public void Dispose()
    {
        _server.Dispose();
        _timeLimit.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task CkCompile_cancels_the_hanging_catalog_refresh_at_its_time_limit()
    {
        var engine = new RecordingBuildEngine();
        var task = new CkCompile
        {
            BuildEngine = engine,
            ConstructionKitFolders = [new TaskItem(Path.Combine(_root, "ConstructionKit"))],
            Compile = true,
            OutputPath = Path.Combine(_root, "out"),
            CkLinkPath = "/docs/",
            PublishCkModel = false,
            GenerateCkDocumentation = false,
            RefreshRemoteCatalogs = true,
            IsLocalCatalogEnabled = true,
            LocalCatalogRootPath = Path.Combine(_root, "catalog"),
            IsPublicGitHubCatalogEnabled = false,
            IsPrivateGitHubCatalogEnabled = true,
            PrivateGitHubCatalogOwner = "testowner",
            PrivateGitHubCatalogRepositoryName = _repositoryName,
            PrivateGitHubCatalogBranch = "main",
            PrivateGitHubCatalogPagesUri = _server.BaseUri.ToString(),
            CompatibilityBaseline = "Local",
            TimeLimitOverride = _timeLimit.Token
        };

        await AssertFailsWithTimeLimitAfterTheServerWasReached(task.Execute, engine, "compile");
    }

    [Fact]
    public async System.Threading.Tasks.Task CkRestore_cancels_the_hanging_catalog_refresh_at_its_time_limit()
    {
        var engine = new RecordingBuildEngine();
        var task = CreateRestoreTask(engine);
        task.TimeLimitOverride = _timeLimit.Token;

        await AssertFailsWithTimeLimitAfterTheServerWasReached(task.Execute, engine, "restore");
    }

    [Fact]
    public async System.Threading.Tasks.Task CkRestore_fails_with_the_time_limit_error_when_its_wall_clock_limit_is_reached()
    {
        var engine = new RecordingBuildEngine();
        var task = CreateRestoreTask(engine);
        task.TaskTimeout = ShortTaskTimeout;

        var run = System.Threading.Tasks.Task.Run(task.Execute, TestContext.Current.CancellationToken);
        var succeeded = await WithinBound(run, "Execute");

        AssertTimeLimitError(succeeded, engine, "restore");
    }

    private CkRestore CreateRestoreTask(RecordingBuildEngine engine) => new()
    {
        BuildEngine = engine,
        ConstructionKitModelConfigFiles = [new TaskItem(Path.Combine(_root, "ConstructionKit", "ckModel.yaml"))],
        OutputPath = Path.Combine(_root, "out"),
        CacheFilePath = Path.Combine(_root, "cache"),
        IsLocalCatalogEnabled = true,
        LocalCatalogRootPath = Path.Combine(_root, "catalog"),
        IsPublicGitHubCatalogEnabled = false,
        IsPrivateGitHubCatalogEnabled = true,
        PrivateGitHubCatalogOwner = "testowner",
        PrivateGitHubCatalogRepositoryName = _repositoryName,
        PrivateGitHubCatalogBranch = "main",
        PrivateGitHubCatalogPagesUri = _server.BaseUri.ToString()
    };

    private async System.Threading.Tasks.Task AssertFailsWithTimeLimitAfterTheServerWasReached(Func<bool> execute,
        RecordingBuildEngine engine, string operation)
    {
        // Execute runs under its own bound, so a regression fails the test instead of hanging it.
        var run = System.Threading.Tasks.Task.Run(execute, TestContext.Current.CancellationToken);
        var serverReachedOrTaskEnded = System.Threading.Tasks.Task.WhenAny(_server.FirstConnectionAccepted, run);
        await WithinBound(serverReachedOrTaskEnded, "The refresh connection to the silent catalog server");
        Assert.True(_server.FirstConnectionAccepted.IsCompleted,
            "the refresh must have reached the silent catalog server before the task ended; logged errors: " +
            string.Join(" | ", engine.Errors));

        _timeLimit.Cancel();
        var succeeded = await WithinBound(run, "Execute");

        AssertTimeLimitError(succeeded, engine, operation);
    }

    private static async System.Threading.Tasks.Task<TResult> WithinBound<TResult>(
        System.Threading.Tasks.Task<TResult> operation, string description)
    {
        try
        {
            return await operation.WaitAsync(Bounded, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            Assert.Fail($"{description} did not end within {Bounded}");
            throw;
        }
    }

    private static void AssertTimeLimitError(bool succeeded, RecordingBuildEngine engine, string operation)
    {
        Assert.False(succeeded);
        var error = Assert.Single(engine.Errors);
        Assert.Contains($"Construction kit {operation} did not complete within", error);
        Assert.Contains("was canceled", error);
    }

    private sealed class RecordingBuildEngine : IBuildEngine
    {
        public List<string> Errors { get; } = [];
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => "test.csproj";

        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e.Message ?? "");
        public void LogWarningEvent(BuildWarningEventArgs e) { }
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogCustomEvent(CustomBuildEventArgs e) { }

        public bool BuildProjectFile(string projectFileName, string[] targetNames, IDictionary globalProperties,
            IDictionary targetOutputs) => true;
    }
}
