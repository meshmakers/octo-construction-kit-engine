using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.ModelCatalogs;

/// <summary>
///     A publish replaces a model file by an atomic rename, which Windows refuses while any handle on the target is
///     open. The catalog's own readers therefore read a file into memory and close it before they parse, and a publish
///     retries the rename with a growing delay while a foreign process holds the file for a while.
/// </summary>
public sealed class LocalFileSystemCatalogSharedReadTests : IDisposable
{
    private static readonly CkModelId ModelId = new("System", "2.5.0");

    private readonly string _root;
    private readonly string _target;
    private readonly ICkJsonSerializer _serializer;
    private readonly LocalFileSystemCatalog _catalog;

    public LocalFileSystemCatalogSharedReadTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "LocalFileSystemCatalogSharedReadTests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _target = Path.Combine(_root, "ck-models", "v2", "s", "System", "2", "ck-system-2.5.0.json");
        _serializer = A.Fake<ICkJsonSerializer>();
        _catalog = new LocalFileSystemCatalog(Options.Create(new LocalFileSystemCatalogOptions
        {
            CacheDirectory = Path.Combine(_root, ".cache"), RootPath = _root
        }), _serializer);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Fact]
    public async Task PublishAsync_ForcedRepublish_SucceedsWhileGetAsyncParsesTheModelFile()
    {
        await PublishContentAsync("{\"v\":1}");

        // The reader stays inside the parse until it is released, like a slow deserialization of a large model.
        var readerInside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReader = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _serializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, A<OperationResult>._,
                A<bool>._))
            .ReturnsLazily(async () =>
            {
                readerInside.SetResult();
                await releaseReader.Task;
                return new CkCompiledModelRoot { ModelId = ModelId };
            });

        var read = Task.Run(() => _catalog.GetAsync(ModelId, new OperationResult()),
            TestContext.Current.CancellationToken);
        try
        {
            await readerInside.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await PublishContentAsync("{\"v\":2}");
        }
        finally
        {
            releaseReader.TrySetResult();
            await read;
        }

        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(_target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_target)!, "*.tmp"));
    }

    // The proof that does not depend on how an operating system treats a rename over an open file: while the catalog
    // parses the model, nothing of the catalog may still hold the file, so another handle can open it exclusively.
    // .NET enforces FileShare on Windows and, through advisory locks, on Linux and macOS.
    [Fact]
    public async Task GetAsync_WhileTheModelIsParsed_TheCatalogHoldsNoHandleOnTheModelFile()
    {
        await PublishContentAsync("{\"v\":1}");

        Exception? exclusiveOpenFailure = null;
        var exclusiveOpenTried = false;
        A.CallTo(() => _serializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, A<OperationResult>._,
                A<bool>._))
            .ReturnsLazily(() =>
            {
                exclusiveOpenTried = true;
                try
                {
                    using var exclusive = new FileStream(_target, FileMode.Open, FileAccess.Read, FileShare.None);
                }
                catch (IOException e)
                {
                    exclusiveOpenFailure = e;
                }

                return Task.FromResult(new CkCompiledModelRoot { ModelId = ModelId });
            });

        await _catalog.GetAsync(ModelId, new OperationResult());

        Assert.True(exclusiveOpenTried, "The catalog never parsed the model file.");
        Assert.Null(exclusiveOpenFailure);
    }

    // A foreign process (another engine, a virus scanner) that holds the model file without delete sharing blocks the
    // rename on Windows until it closes the file; the publish waits for it within its retry budget.
    [Fact]
    public async Task PublishAsync_ForeignProcessHoldsTheModelFileForSeconds_PublishRetriesUntilItIsClosed()
    {
        await PublishContentAsync("{\"v\":1}");

        var foreignHandle = new FileStream(_target, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(4), CancellationToken.None);
            await foreignHandle.DisposeAsync();
        }, CancellationToken.None);
        try
        {
            await PublishContentAsync("{\"v\":2}");
        }
        finally
        {
            await release;
        }

        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(_target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_target)!, "*.tmp"));
    }

    [Fact]
    public async Task PublishAsync_ForeignProcessHoldsTheModelFileBeyondTheBudget_FailsNamingFileAndAttempts()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses a rename over an open file.");
        await PublishContentAsync("{\"v\":1}");
        _catalog.PublishRetryBudget = TimeSpan.FromSeconds(1);

        ModelCatalogException failure;
        await using (new FileStream(_target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            failure = await Assert.ThrowsAsync<ModelCatalogException>(() => PublishContentAsync("{\"v\":2}"));
        }

        var cause = Assert.IsType<IOException>(failure.InnerException);
        Assert.Contains("ck-system-2.5.0.json", cause.Message);
        Assert.Contains("attempt(s) within 1 s", cause.Message);
        Assert.Equal("{\"v\":1}", await File.ReadAllTextAsync(_target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(_target)!, "*.tmp"));
    }

    private Task PublishContentAsync(string content)
    {
        A.CallTo(() => _serializer.SerializeAsync(A<StreamWriter>._, A<CkCompiledModelRoot>._))
            .ReturnsLazily((StreamWriter writer, CkCompiledModelRoot _) => writer.WriteAsync(content));
        return _catalog.PublishAsync(new CkCompiledModelRoot { ModelId = ModelId }, force: true);
    }
}
