using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelRepositories;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.ModelCatalogs;

/// <summary>
/// Unit tests for LocalFileSystemCatalog
/// </summary>
public class LocalFileSystemCatalogTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly LocalFileSystemCatalog _repository;
    private readonly ICkJsonSerializer _mockJsonSerializer;

    public LocalFileSystemCatalogTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "LocalFileSystemCatalogTests", Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDirectory);

        _mockJsonSerializer = A.Fake<ICkJsonSerializer>();
        IOptions<LocalFileSystemCatalogOptions> options = Options.Create(new LocalFileSystemCatalogOptions
        {
            CacheDirectory = _tempDirectory,
            RootPath = _tempDirectory
        });

        _repository = new LocalFileSystemCatalog(options, _mockJsonSerializer);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, true);
        }
    }

    #region Basic Properties Tests

    [Fact]
    public void Order_ShouldReturn10()
    {
        Assert.Equal(10, _repository.Order);
    }

    [Fact]
    public void RepositoryName_ShouldReturnLocalRepository()
    {
        Assert.Equal("LocalFileSystemCatalog", _repository.CatalogName);
    }

    [Fact]
    public void Description_ShouldContainRootPath()
    {
        Assert.Contains(_tempDirectory, _repository.Description);
    }

    [Fact]
    public void CanWrite_ShouldReturnTrue()
    {
        Assert.True(_repository.CanWrite);
    }

    #endregion

    #region IsSupportingSourceIdentifier Tests

    [Fact]
    public void IsSupportingSourceIdentifier_WithNull_ShouldReturnTrue()
    {
        Assert.True(_repository.IsSupportingSourceIdentifier());
    }

    [Fact]
    public void IsSupportingSourceIdentifier_WithNonNull_ShouldReturnFalse()
    {
        Assert.False(_repository.IsSupportingSourceIdentifier("test"));
    }

    #endregion

    #region IsModelIdExistingAsync Tests

    [Fact]
    public async Task IsModelIdExistingAsync_WithExistingModel_ShouldReturnTrue()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        CreateModelFile(modelId);
        await PublishModel(new CkModelId("TestModel", "1.0.0"), null);

        // Act
        var result = await _repository.IsExistingAsync(modelId);

        // Assert
        Assert.True(result);
    }

    [Fact]
    public async Task IsModelIdExistingAsync_WithNonExistingModel_ShouldReturnFalse()
    {
        // Arrange
        var modelId = new CkModelId("NonExistingModel", "1.0.0");

        // Act
        var result = await _repository.IsExistingAsync(modelId);

        // Assert
        Assert.False(result);
    }

    [Fact]
    public async Task IsModelIdExistingAsync_WithVersionRange_EmptyDirectory_ShouldReturnNotExists()
    {
        // Arrange
        var modelIdVersionRange = new CkModelIdVersionRange("TestModel", "1.0.0");

        // Act
        var result = await _repository.IsExistingAsync(modelIdVersionRange);

        // Assert
        Assert.False(result.Exists);
    }

    [Fact]
    public async Task IsModelIdExistingAsync_WithVersionRange_NoMatchingVersions_ShouldReturnNotExists()
    {
        // Arrange
        var modelIdVersionRange = new CkModelIdVersionRange("TestModel", "2.0.0");
        CreateModelFile(new CkModelId("TestModel", "1.0.0"));

        // Act
        var result = await _repository.IsExistingAsync(modelIdVersionRange);

        // Assert
        Assert.False(result.Exists);
    }

    [Fact]
    public async Task IsModelIdExistingAsync_WithVersionRange_MatchingVersion_ShouldReturnExists()
    {
        // Arrange
        var modelIdVersionRange = new CkModelIdVersionRange("TestModel", "1.0.0");
        CreateModelFile(new CkModelId("TestModel", "1.0.0"));
        await PublishModel(new CkModelId("TestModel", "1.0.0"), null);

        // Act
        var result = await _repository.IsExistingAsync(modelIdVersionRange);

        // Assert
        Assert.True(result.Exists);
        Assert.Equal("TestModel", result.ModelId?.Name);
        Assert.Equal("1.0.0", result.ModelId?.Version.ToString());
    }

    [Fact]
    public async Task IsModelIdExistingAsync_WithVersionRange_MultipleVersions_ShouldReturnLatest()
    {
        // Arrange
        var modelIdVersionRange = new CkModelIdVersionRange("TestModel", "[1.0,2.0)");
        CreateModelFile(new CkModelId("TestModel", "1.0.0"));
        CreateModelFile(new CkModelId("TestModel", "1.1.0"));
        CreateModelFile(new CkModelId("TestModel", "1.2.0"));
        await PublishModel(new CkModelId("TestModel", "1.0.0"), null);
        await PublishModel(new CkModelId("TestModel", "1.1.0"), null);
        await PublishModel(new CkModelId("TestModel", "1.2.0"), null);

        // Act
        var result = await _repository.IsExistingAsync(modelIdVersionRange);

        // Assert
        Assert.True(result.Exists);
        Assert.Equal("TestModel", result.ModelId?.Name);
        Assert.Equal("1.2.0", result.ModelId?.Version.ToString());
    }

    // AB#5661: a parallel build shares the cache file; a concurrent publish can overwrite it with a
    // snapshot taken before a sibling model was published. Lookups must answer from disk, not the cache.
    [Fact]
    public async Task IsExistingAsync_WithVersionRange_StaleCache_ResolvesVersionPublishedOnDisk()
    {
        await PublishModel(new CkModelId("System", "2.4.0"), null);
        // Cache file is fresh and only knows 2.4.0; 2.5.0 lands on disk without refreshing it.
        WriteCompiledModelFileOnly(new CkModelId("System", "2.5.0"));

        var floorAtNewMinor = await _repository.IsExistingAsync(new CkModelIdVersionRange("System", "[2.5,3.0)"));
        var wideRange = await _repository.IsExistingAsync(new CkModelIdVersionRange("System", "[2.0,3.0)"));
        var exact = await _repository.IsExistingAsync(new CkModelId("System", "2.5.0"));

        Assert.True(floorAtNewMinor.Exists);
        Assert.Equal("System-2.5.0", floorAtNewMinor.ModelId?.FullName);
        Assert.Equal("System-2.5.0", wideRange.ModelId?.FullName);
        Assert.True(exact);
    }

    [Fact]
    public async Task IsExistingAsync_WithVersionRange_StaleCacheListsDeletedVersion_DoesNotResolveIt()
    {
        await PublishModel(new CkModelId("System", "2.4.0"), null);
        await PublishModel(new CkModelId("System", "2.5.0"), null);
        File.Delete(Path.Combine(_tempDirectory, "ck-models", "v2", "s", "System", "2", "ck-system-2.5.0.json"));

        var result = await _repository.IsExistingAsync(new CkModelIdVersionRange("System", "[2.0,3.0)"));

        Assert.Equal("System-2.4.0", result.ModelId?.FullName);
        Assert.False(await _repository.IsExistingAsync(new CkModelId("System", "2.5.0")));
    }

    [Fact]
    public async Task IsExistingAsync_WithVersionRange_IgnoresForeignAndMalformedFiles()
    {
        WriteCompiledModelFileOnly(new CkModelId("System", "2.4.0"));
        var majorDir = Path.Combine(_tempDirectory, "ck-models", "v2", "s", "System", "2");
        await File.WriteAllTextAsync(Path.Combine(majorDir, "ck-system-not.a.version.json"), "{}",
            TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(majorDir, "ck-other-9.9.9.json"), "{}",
            TestContext.Current.CancellationToken);

        var result = await _repository.IsExistingAsync(new CkModelIdVersionRange("System", "[2.0,10.0)"));

        Assert.Equal("System-2.4.0", result.ModelId?.FullName);
    }

    // Review M10: lookups trust file existence, so a reader must never see a half-written model file. The reader
    // goes through the catalog's own read path (GetAsync) while forced republishes replace the file; on Windows a
    // reader that held the file while it parsed made the republish fail.
    [Fact]
    public async Task PublishAsync_ForcedRepublishWhileGetAsyncReads_ReaderNeverSeesAPartialFile_AndNoTempFilesRemain()
    {
        var modelId = new CkModelId("System", "2.5.0");
        var payload = "{\"start\":true," + new string('x', 2_000_000) + "\"end\":true}";
        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, A<CkCompiledModelRoot>._))
            .ReturnsLazily((StreamWriter writer, CkCompiledModelRoot _) => writer.WriteAsync(payload));
        var partialReads = 0;
        var reads = 0;
        // The fake parser reads the whole stream it is given, as the real one does, and checks what it saw.
        A.CallTo(() => _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._,
                A<OperationResult>._, A<bool>._))
            .ReturnsLazily(async (Stream stream, string _, OperationResult _, bool _) =>
            {
                using var streamReader = new StreamReader(stream, leaveOpen: true);
                var text = await streamReader.ReadToEndAsync(CancellationToken.None);
                Interlocked.Increment(ref reads);
                if (text.Length != payload.Length || !text.StartsWith("{\"start\":true", StringComparison.Ordinal) ||
                    !text.EndsWith("\"end\":true}", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref partialReads);
                }

                return new CkCompiledModelRoot { ModelId = modelId };
            });
        var target = Path.Combine(_tempDirectory, "ck-models", "v2", "s", "System", "2", "ck-system-2.5.0.json");

        await _repository.PublishAsync(new CkCompiledModelRoot { ModelId = modelId }, force: true);
        using var cts = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await _repository.GetAsync(modelId, new OperationResult());
                }
                catch (IOException)
                {
                    // the instant of the rename itself may refuse an open on Windows; that is not a partial read
                }
                catch (UnauthorizedAccessException)
                {
                    // same as above
                }
            }
        }, CancellationToken.None);

        try
        {
            for (var i = 0; i < 15; i++)
            {
                await _repository.PublishAsync(new CkCompiledModelRoot { ModelId = modelId }, force: true);
            }
        }
        finally
        {
            // A failed publish must not leave the reader running into Dispose, which deletes the directory.
            await cts.CancelAsync();
            await reader;
        }

        Assert.True(reads > 0, "the reader never read the model file");
        Assert.Equal(0, partialReads);
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.tmp"));
        Assert.True((await _repository.IsExistingAsync(new CkModelIdVersionRange("System", "[2.0,3.0)"))).Exists);
    }

    // Review N3: parallel octo-ckc processes publishing sibling models must not lose index entries.
    [Fact]
    public async Task PublishAsync_ParallelPublishersOnOneRoot_KeepEveryIndexEntry()
    {
        // Many versions of few models: every publisher rewrites the same major-version index.
        var models = Enumerable.Range(0, 64)
            .Select(i => new CkModelId($"Parallel{i % 2}", $"1.{i / 2}.0"))
            .ToList();

        // One catalog instance per publisher, like separate processes sharing the catalog root.
        await Task.WhenAll(models.Select(modelId => Task.Run(async () =>
        {
            var serializer = A.Fake<ICkJsonSerializer>();
            var catalog = new LocalFileSystemCatalog(Options.Create(new LocalFileSystemCatalogOptions
            {
                CacheDirectory = Path.Combine(_tempDirectory, $"cache-{Guid.NewGuid():N}"),
                RootPath = _tempDirectory
            }), serializer);
            await catalog.PublishAsync(new CkCompiledModelRoot { ModelId = modelId }, force: true);
        }, TestContext.Current.CancellationToken)));

        await _repository.RefreshCatalogAsync(forceRefresh: true);
        var listed = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken)
            .Select(r => r.ModelId)
            .ToHashSet();

        Assert.All(models, m => Assert.Contains(m, listed));
        Assert.Empty(Directory.EnumerateFiles(_tempDirectory, "*.tmp", SearchOption.AllDirectories));
    }

    #endregion

    #region GetModelAsync Tests

    [Fact]
    public async Task GetModelAsync_WithExistingModel_ShouldReturnModel()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var expectedModel = new CkCompiledModelRoot { ModelId = modelId };
        CreateModelFile(modelId);
        await PublishModel(new CkModelId("TestModel", "1.0.0"), null);

        var operationResult = new OperationResult();
        A.CallTo(() => _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, operationResult, A<bool>._))
            .Returns(Task.FromResult(expectedModel));

        // Act
        var result = await _repository.GetAsync(modelId, operationResult);

        // Assert
        Assert.Equal(expectedModel, result);
        A.CallTo(() => _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, operationResult, A<bool>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetModelAsync_WithNonExistingModel_ShouldThrowModelCatalogException()
    {
        // Arrange
        var modelId = new CkModelId("NonExistingModel", "1.0.0");
        var operationResult = new OperationResult();

        // Act & Assert
        var exception =
            await Assert.ThrowsAsync<ModelCatalogException>(() => _repository.GetAsync(modelId, operationResult));

        Assert.Contains("not found", exception.Message);
        Assert.Contains("NonExistingModel-1.0.0", exception.Message);
    }

    [Fact]
    public async Task GetModelAsync_WithDeserializationErrors_ShouldThrowModelCatalogException()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        CreateModelFile(modelId);
        await PublishModel(new CkModelId("TestModel", "1.0.0"), null);

        var operationResult = new OperationResult();
        operationResult.AddMessage(new OperationMessage(MessageLevel.Error, "Test", 1, "Deserialization failed"));

        A.CallTo(() => _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, operationResult, A<bool>._))
            .Returns(Task.FromResult(new CkCompiledModelRoot { ModelId = modelId }));

        // Act & Assert
        var exception =
            await Assert.ThrowsAsync<ModelCatalogException>(() => _repository.GetAsync(modelId, operationResult));

        Assert.Contains("Error", exception.Message);
    }

    #endregion

    #region PublishAsync Tests

    [Fact]
    public async Task PublishModelAsync_NewModel_ShouldCreateFileAndIndexes()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var description = "Test model description";
        var compiledModel = new CkCompiledModelRoot
        {
            ModelId = modelId,
            Description = description
        };

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .Returns(Task.CompletedTask);

        // Act
        await _repository.PublishAsync(compiledModel);

        // Assert
        var expectedPath = Path.Combine(_tempDirectory, "ck-models", "v2", "t", "TestModel", "1",
            "ck-testmodel-1.0.0.json");
        Assert.True(File.Exists(expectedPath));

        // Verify catalog was created
        var catalogPath = Path.Combine(_tempDirectory, "ck-models", "v2", "catalog.json");
        Assert.True(File.Exists(catalogPath));

        // Verify model catalog was created
        var modelCatalog = Path.Combine(_tempDirectory, "ck-models", "v2", "t", "TestModel", "catalog.json");
        Assert.True(File.Exists(modelCatalog));

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PublishModelAsync_ExistingModelWithoutForce_ShouldThrowModelCatalogException()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var compiledModel = new CkCompiledModelRoot { ModelId = modelId };
        CreateModelFile(modelId);
        await _repository.PublishAsync(compiledModel);

        // Act & Assert
        var exception = await Assert.ThrowsAsync<ModelCatalogException>(() => _repository.PublishAsync(compiledModel));

        Assert.Contains("already exists", exception.Message);
    }

    [Fact]
    public async Task PublishModelAsync_ExistingModelWithForce_ShouldOverwriteFile()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var compiledModel = new CkCompiledModelRoot { ModelId = modelId };
        CreateModelFile(modelId);

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .Returns(Task.CompletedTask);

        // Act
        await _repository.PublishAsync(compiledModel, force: true);

        // Assert
        var expectedPath = Path.Combine(_tempDirectory, "ck-models", "TestModel", "1", "ck-testmodel-1.0.0.json");
        Assert.True(File.Exists(expectedPath));

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PublishModelAsync_SerializationError_ShouldThrowModelCatalogException()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var compiledModel = new CkCompiledModelRoot { ModelId = modelId };

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .Throws(new InvalidOperationException("Serialization failed"));

        // Act & Assert
        var exception = await Assert.ThrowsAsync<ModelCatalogException>(() => _repository.PublishAsync(compiledModel));

        Assert.Contains("failed", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublishModelAsync_OverwritingWithShorterCatalogContent_ShouldTruncateFile()
    {
        // Regression: catalog writers used File.OpenWrite which does not truncate.
        // Overwriting a long catalog.json with shorter content left trailing bytes
        // from the previous write, producing JSON like "}\n  }" which broke
        // GetModelLibraryVersionsCatalogAsync with "'}' is invalid after a single JSON value".
        var modelId = new CkModelId("TestModel", "1.0.0");
        var longDescription = new string('x', 2000);

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, A<CkCompiledModelRoot>._))
            .Returns(Task.CompletedTask);
        A.CallTo(() =>
                _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, A<OperationResult>._,
                    A<bool>._))
            .Returns(Task.FromResult(new CkCompiledModelRoot { ModelId = modelId }));

        await _repository.PublishAsync(new CkCompiledModelRoot { ModelId = modelId, Description = longDescription });

        var catalogPath = Path.Combine(_tempDirectory, "ck-models", "v2", "t", "TestModel", "1", "catalog.json");
        var sizeAfterLongWrite = new FileInfo(catalogPath).Length;

        // Force-overwrite with empty description — produces a strictly shorter catalog.
        await _repository.PublishAsync(
            new CkCompiledModelRoot { ModelId = modelId, Description = string.Empty },
            force: true);

        var sizeAfterShortWrite = new FileInfo(catalogPath).Length;
        Assert.True(sizeAfterShortWrite < sizeAfterLongWrite,
            $"Catalog file must be truncated. Was {sizeAfterLongWrite}, now {sizeAfterShortWrite}.");

        // Must be a single, well-formed JSON document — no trailing bytes from prior write.
        await using var fileStream = File.OpenRead(catalogPath);
        using var doc = await System.Text.Json.JsonDocument.ParseAsync(fileStream,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, doc.RootElement.ValueKind);
    }

    #endregion

    #region ListAsync Tests

    [Fact]
    public void ListCkModelsAsync_EmptyRepository_ShouldReturnEmptyList()
    {
        // Act
        var result = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Empty(result);
    }

    [Fact]
    public async Task ListCkModelsAsync_WithModels_ShouldReturnModelsWithDescriptions()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var description = "Test description";
        await PublishModel(modelId, description);

        // Act
        var result = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
        var model = result.First();
        Assert.Equal("LocalFileSystemCatalog", model.CatalogName);
        Assert.Equal("TestModel", model.ModelId.Name);
        Assert.Equal("1.0.0", model.ModelId.Version.ToString());
        Assert.Equal(description, model.Description);
    }

    [Fact]
    public async Task ListCkModelsAsync_WithMultipleModels_ShouldReturnAllModels()
    {
        // Arrange
        await PublishModel(new CkModelId("Model1", "1.0.0"), "Description 1");
        await PublishModel(new CkModelId("Model2", "2.0.0"), "Description 2");

        // Act
        var result = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Equal(2, result.Count);
        Assert.Contains(result, m => m.ModelId.Name == "Model1");
        Assert.Contains(result, m => m.ModelId.Name == "Model2");
    }

    [Fact]
    public async Task ListCkModelsAsync_WithInvalidVersionInCatalog_ShouldSkipInvalidEntries()
    {
        // Arrange
        await PublishModel(new CkModelId("ValidModel", "1.0.0"), "Valid description");

        // Manually create catalog with invalid version
        var catalog = """
                      {
                        "version": "1.0",
                        "updatedAt": "2023-01-01T00:00:00Z",
                        "models": [
                          {
                            "modelName": "ValidModel",
                            "latestVersion": "1.0.0",
                            "description": "Valid description",
                            "indexPath": "ValidModel/index.json"
                          },
                          {
                            "modelName": "InvalidModel",
                            "latestVersion": "invalid.version",
                            "description": "Invalid description",
                            "indexPath": "InvalidModel/index.json"
                          }
                        ]
                      }
                      """;

        var catalogPath = Path.Combine(_tempDirectory, "ck-models", "catalog.json");
        await File.WriteAllTextAsync(catalogPath, catalog, TestContext.Current.CancellationToken);

        // Act
        var result = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
        Assert.Equal("ValidModel", result.First().ModelId.Name);
    }

    #endregion

    #region SearchAsync Tests

    [Fact]
    public async Task SearchCkModelsAsync_EmptySearchTerm_ShouldReturnAllModels()
    {
        // Arrange
        await PublishModel(new CkModelId("TestModel", "1.0.0"), "Description");

        // Act
        var result = _repository.SearchAsync("", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
    }

    [Fact]
    public async Task SearchCkModelsAsync_NullSearchTerm_ShouldReturnAllModels()
    {
        // Arrange
        await PublishModel(new CkModelId("TestModel", "1.0.0"), "Description");

        // Act
        var result = _repository.SearchAsync(null!, null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
    }

    [Fact]
    public async Task SearchCkModelsAsync_MatchingModelName_ShouldReturnMatchingModels()
    {
        // Arrange
        await PublishModel(new CkModelId("TestModel", "1.0.0"), "Description");
        await PublishModel(new CkModelId("OtherModel", "1.0.0"), "Description");

        // Act
        var result = _repository.SearchAsync("Test", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
        Assert.Equal("TestModel", result.First().ModelId.Name);
    }

    [Fact]
    public async Task SearchCkModelsAsync_MatchingDescription_ShouldReturnMatchingModels()
    {
        // Arrange
        await PublishModel(new CkModelId("Model1", "1.0.0"), "Contains keyword special");
        await PublishModel(new CkModelId("Model2", "1.0.0"), "Normal description");

        // Act
        var result = _repository.SearchAsync("special", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
        Assert.Equal("Model1", result.First().ModelId.Name);
    }

    [Fact]
    public async Task SearchCkModelsAsync_CaseInsensitive_ShouldReturnMatchingModels()
    {
        // Arrange
        await PublishModel(new CkModelId("TestModel", "1.0.0"), "Description");

        // Act
        var result = _repository.SearchAsync("testmodel", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Single(result);
        Assert.Equal("TestModel", result.First().ModelId.Name);
    }

    [Fact]
    public async Task SearchCkModelsAsync_NoMatches_ShouldReturnEmptyList()
    {
        // Arrange
        await PublishModel(new CkModelId("TestModel", "1.0.0"), "Description");

        // Act
        var result = _repository.SearchAsync("nonexistent", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        // Assert
        Assert.Empty(result);
    }

    #endregion

    #region Helper Methods

    private void CreateModelFile(CkModelId modelId)
    {
        var modelPath = Path.Combine(_tempDirectory, "ck-models", modelId.Name);
        var modelVersionPath = Path.Combine(modelPath, modelId.Version.Major.ToString());
        var compiledModelFile = $"ck-{modelId.Name.ToLower()}-{modelId.Version}.json";
        var compiledModelFilePath = Path.Combine(modelVersionPath, compiledModelFile);

        Directory.CreateDirectory(modelVersionPath);
        File.WriteAllText(compiledModelFilePath, "{}");
    }


    /// <summary>Writes a compiled model file in the published layout without touching any index or the cache.</summary>
    private void WriteCompiledModelFileOnly(CkModelId modelId)
    {
        var majorDir = Path.Combine(_tempDirectory, "ck-models", "v2", modelId.Name[0].ToString().ToLower(),
            modelId.Name, modelId.Version.Major.ToString());
        Directory.CreateDirectory(majorDir);
        File.WriteAllText(Path.Combine(majorDir, $"ck-{modelId.Name.ToLower()}-{modelId.Version}.json"), "{}");
    }

    private async Task PublishModel(CkModelId modelId, string? description)
    {
        var compiledModel = new CkCompiledModelRoot
        {
            ModelId = modelId,
            Description = description
        };

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .Returns(Task.CompletedTask);

        await _repository.PublishAsync(compiledModel);
    }

    #endregion

    #region Integration Tests

    [Fact]
    public async Task PublishAndRetrieve_FullWorkflow_ShouldWorkCorrectly()
    {
        // Arrange
        var modelId = new CkModelId("TestModel", "1.0.0");
        var description = "Integration test description";
        var compiledModel = new CkCompiledModelRoot
        {
            ModelId = modelId,
            Description = description
        };

        A.CallTo(() => _mockJsonSerializer.SerializeAsync(A<StreamWriter>._, compiledModel))
            .Returns(Task.CompletedTask);
        A.CallTo(() =>
                _mockJsonSerializer.DeserializeCompiledModelRootAsync(A<Stream>._, A<string>._, A<OperationResult>._, A<bool>._))
            .Returns(Task.FromResult(compiledModel));

        // Act - Publish
        await _repository.PublishAsync(compiledModel);

        // Act - Check existence
        var exists = await _repository.IsExistingAsync(modelId);
        var existsWithRange = await _repository.IsExistingAsync(
            new CkModelIdVersionRange("TestModel", "1.0.0"));

        // Act - Retrieve
        var operationResult = new OperationResult();
        var retrievedModel = await _repository.GetAsync(modelId, operationResult);

        // Act - List and Search
        var listedModels = _repository.ListAsync(null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();

        var searchedModels = _repository.SearchAsync("Test", null)
            .ToBlockingEnumerable(cancellationToken: TestContext.Current.CancellationToken).ToList();


        // Assert
        Assert.True(exists);
        Assert.True(existsWithRange.Exists);
        Assert.Equal(compiledModel, retrievedModel);
        Assert.Single(listedModels);
        Assert.Single(searchedModels);
        Assert.Equal(description, listedModels.First().Description);
        Assert.Equal(description, searchedModels.First().Description);
    }

    #endregion
}