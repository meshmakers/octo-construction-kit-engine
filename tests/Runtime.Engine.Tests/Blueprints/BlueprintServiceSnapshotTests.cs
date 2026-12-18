using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs.DataTransferObjects;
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
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
/// AB#11302 - a blueprint update saves the values it overwrites before its first change and says whether it can be undone.
/// The real snapshot store runs on a fake repository whose writes become visible with the commit only.
/// </summary>
public class BlueprintServiceSnapshotTests
{
    private const string TenantId = "tenant-a";
    private const string Personal = "personal-value-of-the-tenant";
    private static readonly BlueprintId V1 = new("Shop-1.0.0");
    private static readonly BlueprintId V2 = new("Shop-2.0.0");
    private static readonly RtCkId<CkTypeId> RuleType = new("Test-1.0.0/Rule");
    private static readonly RtCkId<CkTypeId> BackupType = new("System", "BlueprintBackup");
    private static readonly CkId<CkAttributeId> Threshold = new("Test-1.0.0/Threshold");
    private static readonly CkId<CkAttributeId> Note = new("Test-1.0.0/Note");
    private static readonly CkId<CkAttributeId> Token = new("Test-1.0.0/Token");
    private const string Envelope = "enc:v2:k1:AAECAwQFBgcICQoLce30XInwk1La5ADQECWjFW2r_6nUXsA";

    private readonly IBlueprintCatalogManager _catalog = A.Fake<IBlueprintCatalogManager>();
    private readonly ICatalogService _ckCatalog = A.Fake<ICatalogService>();
    private readonly ITenantBlueprintHistory _history = A.Fake<ITenantBlueprintHistory>();
    private readonly ITenantBlueprintInstallations _installations = A.Fake<ITenantBlueprintInstallations>();
    private readonly IRuntimeRepositoryProvider _repositoryProvider = A.Fake<IRuntimeRepositoryProvider>();
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly IImportRtModelCommand _import = A.Fake<IImportRtModelCommand>();
    private readonly IRtYamlSerializer _serializer = A.Fake<IRtYamlSerializer>();
    private readonly IBlueprintDependencyResolver _resolver = A.Fake<IBlueprintDependencyResolver>();
    private readonly ICkModelUpgradeService _upgrade = A.Fake<ICkModelUpgradeService>();
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly BlueprintSnapshotOptions _options = new();
    private readonly CapturingLogger<BlueprintService> _serviceLog = new();
    private readonly CapturingLogger<EntityBlueprintSnapshotStore> _storeLog = new();

    private readonly Dictionary<string, (string Key, int Threshold)[]> _seeds = [];
    private readonly Dictionary<string, List<CkModelIdVersionRange>> _ckDependencies = [];
    private readonly List<RtEntity> _tenant = [];
    private readonly List<RtEntity> _backups = [];
    private readonly List<string> _order = [];
    private bool _failInsert;
    private bool _failImport;

    public BlueprintServiceSnapshotTests()
    {
        A.CallTo(() => _catalog.IsExistingAsync(A<BlueprintId>._, A<object?>._)).Returns(true);
        A.CallTo(() => _catalog.GetAsync(A<BlueprintId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .ReturnsLazily((BlueprintId id, OperationResult _, object? _, CancellationToken? _) => Task.FromResult(Meta(id)));
        A.CallTo(() => _catalog.TryOpenBlueprintFileAsync(A<BlueprintId>._, A<string>._, A<object?>._, A<CancellationToken>._))
            .ReturnsLazily(() => Task.FromResult<Stream?>(new MemoryStream()));
        A.CallTo(() => _serializer.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .ReturnsLazily((Stream _, string location, OperationResult _) =>
                Task.FromResult(BuildSeed(_seeds[location[..location.IndexOf('/')]])));

        A.CallTo(() => _repositoryProvider.GetRepositoryAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IRuntimeRepository?>(_repository));
        A.CallTo(() => _repositoryProvider.EnsureCkModelInstalledAsync(A<string>._, A<CkModelId>._, A<OperationResult>._,
            A<CancellationToken>._)).Invokes(() => _order.Add("ck"));
        GivenInstalledCkModels(("Test", "1.0.0"));

        A.CallTo(() => _repository.TenantId).Returns(TenantId);
        A.CallTo(() => _repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
            .ReturnsLazily((RtCkId<CkTypeId> type) =>
                Task.FromResult(new RtEntity(type, OctoObjectId.GenerateNewId(), new Dictionary<string, object?>())));
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions _, int? _, int? _) =>
                Task.FromResult(Set(type.Equals(BackupType) ? _backups : _tenant)));
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> _, IReadOnlyList<OctoObjectId> ids, RtEntityQueryOptions _,
                int? _, int? _) => Task.FromResult(Set(_tenant.Where(t => ids.Contains(t.RtId)))));
        A.CallTo(() => _repository.DeleteOneRtEntityByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._, A<OctoObjectId>._,
                A<DeleteOptions>._))
            .Invokes((IOctoSession _, RtCkId<CkTypeId> type, OctoObjectId id, DeleteOptions _) =>
                (type.Equals(BackupType) ? _backups : _tenant).RemoveAll(e => e.RtId.Equals(id)));
        A.CallTo(() => _repository.GetSessionAsync()).ReturnsLazily(() =>
        {
            var session = A.Fake<IOctoSession>();
            var inserted = new List<RtEntity>();
            A.CallTo(() => _repository.InsertOneRtEntityAsync(session, A<RtCkId<CkTypeId>>._, A<RtEntity>._))
                .Invokes((IOctoSession _, RtCkId<CkTypeId> _, RtEntity entity) =>
                {
                    if (_failInsert)
                    {
                        throw new InvalidOperationException("store down");
                    }

                    inserted.Add(entity);
                });
            A.CallTo(() => session.CommitTransactionAsync()).Invokes(() =>
            {
                if (inserted.Count > 0)
                {
                    _order.Add("backup");
                }

                _backups.AddRange(inserted);
                inserted.Clear();
            });
            return Task.FromResult(session);
        });

        A.CallTo(() => _import.ImportModelAsync(A<IRuntimeRepository>._, A<RtModelRootTcDto>._, A<ImportStrategy>._,
                A<CancellationToken?>._, A<RtImportBlankingPolicy>._, A<IReadOnlyCollection<RtImportBlankingConfirmation>?>._))
            .Invokes((IRuntimeRepository _, RtModelRootTcDto root, ImportStrategy _, CancellationToken? _,
                RtImportBlankingPolicy _, IReadOnlyCollection<RtImportBlankingConfirmation>? _) => Import(root));
        A.CallTo(() => _upgrade.UpgradeModelsAsync(A<string>._, A<IEnumerable<CkModelIdVersionRange>>._,
                A<CkMigrationOptions?>._, A<IReadOnlyDictionary<string, string>?>._, A<CancellationToken>._))
            .Returns(Task.FromResult(new CkModelUpgradeResult { Success = true }));
        GivenRuleTypeKnown();
        GivenInstalled(V1);
    }

    // ---- harness ----------------------------------------------------------------------------------

    private EntityBlueprintSnapshotStore Store => new(_repositoryProvider, Options.Create(_options), _storeLog);

    private BlueprintService CreateService() => new(_cache, _catalog, _history, A.Fake<IBlueprintMigrationExecutor>(),
        A.Fake<IBlueprintMigrationParser>(), _upgrade, _repositoryProvider, () => _import, _serializer,
        A.Fake<IBlueprintNotifications>(), _resolver, _installations, VariableProvider(), _serviceLog,
        snapshotStore: Store, snapshotOptions: Options.Create(_options), ckCatalogService: _ckCatalog);

    private static IBlueprintVariableProvider VariableProvider()
    {
        var provider = A.Fake<IBlueprintVariableProvider>();
        A.CallTo(() => provider.GetVariablesAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>()));
        return provider;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<BlueprintUpdateResult> Update(BlueprintUpdateMode mode = BlueprintUpdateMode.Merge,
        BlueprintSnapshotMode snapshot = BlueprintSnapshotMode.Required) =>
        CreateService().ApplyUpdateAsync(TenantId, V2, mode, new BlueprintUpdateOptions { Snapshot = snapshot }, Ct);

    private async Task<BlueprintSnapshot> SingleSnapshot()
    {
        var header = Assert.Single(await Store.ListAsync(TenantId, "Shop", Ct));
        return (await Store.GetAsync(TenantId, header.Id, Ct))!;
    }

    private static OctoObjectId IdOf(string key) =>
        new(Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..24]
            .ToLowerInvariant());

    private static IResultSet<RtEntity> Set(IEnumerable<RtEntity> items)
    {
        var set = A.Fake<IResultSet<RtEntity>>();
        A.CallTo(() => set.Items).Returns(items.ToList());
        return set;
    }

    private BlueprintMetaRootDto Meta(BlueprintId id) => new()
    {
        BlueprintId = id, SeedDataPath = "seed.yaml", CkModelDependencies = _ckDependencies.GetValueOrDefault(id.FullName)
    };

    private static RtModelRootTcDto BuildSeed((string Key, int Threshold)[] specs)
    {
        var root = new RtModelRootTcDto();
        foreach (var (key, threshold) in specs)
        {
            root.Entities.Add(new RtEntityTcDto
            {
                RtId = IdOf(key), CkTypeId = RuleType, RtWellKnownName = key,
                Attributes =
                [
                    new RtAttributeTcDto { Id = Threshold.ToRtCkId(), Value = threshold },
                    new RtAttributeTcDto { Id = Note.ToRtCkId(), Value = "same" }
                ]
            });
        }

        return root;
    }

    /// <summary>The upsert by rtId; with <see cref="_failImport" /> it stops after the first entity.</summary>
    private void Import(RtModelRootTcDto root)
    {
        _order.Add("import");
        foreach (var dto in root.Entities)
        {
            var stored = _tenant.FirstOrDefault(t => t.RtId.Equals(dto.RtId));
            if (stored == null)
            {
                stored = new RtEntity(RuleType, dto.RtId, new Dictionary<string, object?>()) { RtWellKnownName = dto.RtWellKnownName };
                _tenant.Add(stored);
            }

            stored.SetAttributeValue("Threshold", AttributeValueTypesDto.Integer,
                dto.Attributes.Single(a => a.Id.Equals(Threshold.ToRtCkId())).Value);
            stored.SetAttributeValue("Note", AttributeValueTypesDto.String, "same");
            stored.SetAttributeValue("RtBlueprintSource", AttributeValueTypesDto.String, V2.FullName);
            stored.SetAttributeValue("RtBlueprintLocked", AttributeValueTypesDto.Boolean, true);
            if (_failImport)
            {
                throw new InvalidOperationException("import stopped");
            }
        }
    }

    private RtEntity GivenTenantEntity(string key, int threshold, string note = "same")
    {
        var entity = new RtEntity(RuleType, IdOf(key), new Dictionary<string, object?>
        {
            ["RtBlueprintSource"] = V1.FullName, ["RtBlueprintLocked"] = true, ["Threshold"] = threshold, ["Note"] = note
        }) { RtWellKnownName = key };
        _tenant.Add(entity);
        return entity;
    }

    private void GivenInstalled(BlueprintId id)
    {
        A.CallTo(() => _history.GetCurrentByBlueprintNameAsync(TenantId, id.Name, A<CancellationToken>._))
            .Returns(Task.FromResult<TenantBlueprintInfo?>(new TenantBlueprintInfo { BlueprintId = id, AppliedAt = DateTime.UtcNow }));
        A.CallTo(() => _installations.GetByBlueprintNameAsync(TenantId, id.Name, A<CancellationToken>._))
            .Returns(Task.FromResult<BlueprintInstallation?>(new BlueprintInstallation
            {
                BlueprintId = id, InstalledAt = DateTime.UtcNow, LastUpdatedAt = DateTime.UtcNow, IsDependency = false
            }));
    }

    private void GivenInstalledCkModels(params (string Name, string Version)[] models)
    {
        IReadOnlyDictionary<string, string> versions = models.ToDictionary(m => m.Name, m => m.Version);
        A.CallTo(() => _repositoryProvider.GetSchemaVersionsAsync(TenantId, A<CancellationToken>._)).Returns(Task.FromResult(versions));
        A.CallTo(() => _upgrade.GetInstalledVersionsAsync(TenantId, A<CancellationToken>._)).Returns(Task.FromResult(versions));
    }

    /// <summary>The catalog offers Test-1.1.0, with or without a migration step.</summary>
    private void GivenCkModelUpdate(bool migratesData, string acceptedByV1 = "Test-[1.0,2.0)")
    {
        _ckDependencies[V1.FullName] = [new CkModelIdVersionRange(acceptedByV1)];
        _ckDependencies[V2.FullName] = [new CkModelIdVersionRange("Test-[1.1.0,2.0)")];
        var model = new CkCompiledModelRoot { ModelId = new CkModelId("Test-1.1.0") };
        if (migratesData)
        {
            model.Migrations = new CkCompiledMigrationDataDto
            {
                Meta = new CkMigrationMetaDto { CkModelId = "Test" },
                Scripts =
                [
                    new CkMigrationScriptDto
                    {
                        SourceVersion = "1.0.0", TargetVersion = "1.1.0", Steps = [new CkMigrationStepDto { StepId = "s1", Action = CkMigrationActionType.Update }]
                    }
                ]
            };
        }

        A.CallTo(() => _ckCatalog.GetAsync(A<CkModelId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .Returns(Task.FromResult<CkCompiledModelRoot?>(model));
    }

    private void GivenRuleTypeKnown()
    {
        var attributes = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
        {
            [Threshold] = Attribute(Threshold, AttributeValueTypesDto.Integer),
            [Note] = Attribute(Note, AttributeValueTypesDto.String),
            [Token] = Attribute(Token, AttributeValueTypesDto.Secret)
        };
        var graph = new CkTypeGraph(new CkId<CkTypeId>("Test-1.0.0/Rule"), isAbstract: false, isFinal: false,
            isCollectionRoot: false, baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null,
            derivedTypes: [], definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: "test", enableChangeStreamPreAndPostImages: false);
        CkTypeGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, RuleType, out ignored)).Returns(true)
            .AssignsOutAndRefParameters(graph);
    }

    private static CkTypeAttributeGraph Attribute(CkId<CkAttributeId> id, AttributeValueTypesDto type) =>
        new(id, new CkTypeAttributeDto { CkAttributeId = id, AttributeName = id.ElementId.Name, IsOptional = true },
            new CkAttributeGraph(id, new CkAttributeDto { AttributeId = id.ElementId.Name, ValueType = type }));

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Add($"{formatter(state, exception)} {exception}");
    }

    // ---- what is saved ------------------------------------------------------------------------------

    [Fact]
    public async Task Update_SavesOnlyTheChangedValues()
    {
        _seeds[V2.FullName] = [("changed", 5), ("unchanged", 1), ("new", 7)];
        GivenTenantEntity("changed", 1);
        GivenTenantEntity("unchanged", 1);

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        Assert.Equal(result.SnapshotId, snapshot.Id);
        Assert.Equal(("1.0.0", "2.0.0", "Merge"), (snapshot.FromVersion, snapshot.ToVersion, snapshot.Mode));
        Assert.Equal(BlueprintSnapshotState.Completed, snapshot.State);
        Assert.True(result.Reversibility!.IsReversible, string.Join("; ", result.Reversibility.Reasons.Select(r => r.Message)));

        string[] stamps = ["RtBlueprintAppliedAt", "RtBlueprintLocked", "RtBlueprintSource"];
        var changed = snapshot.Entities.Single(e => e.WellKnownName == "changed");
        Assert.Equal(BlueprintSnapshotAction.Changed, changed.Action);
        Assert.Equal(["Threshold"], changed.Attributes.Select(a => a.Name).Except(stamps));
        var threshold = changed.Attributes.Single(a => a.Name == "Threshold");
        Assert.Equal((1, 5), (threshold.Before!.Value.GetInt32(), threshold.Written!.Value.GetInt32()));

        var unchanged = snapshot.Entities.Single(e => e.WellKnownName == "unchanged");
        Assert.Empty(unchanged.Attributes.Select(a => a.Name).Except(stamps));
        Assert.Equal(V1.FullName, unchanged.Attributes.Single(a => a.Name == "RtBlueprintSource").Before!.Value.GetString());

        Assert.Equal(BlueprintSnapshotAction.Added, snapshot.Entities.Single(e => e.WellKnownName == "new").Action);
    }

    [Fact]
    public async Task FullUpdate_SavesADeletedEntityWhole()
    {
        _seeds[V2.FullName] = [("kept", 1)];
        GivenTenantEntity("kept", 1);
        GivenTenantEntity("orphan", 3, Personal);

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(_tenant, e => e.RtWellKnownName == "orphan");
        var orphan = (await SingleSnapshot()).Entities.Single(e => e.WellKnownName == "orphan");
        Assert.Equal(BlueprintSnapshotAction.Deleted, orphan.Action);
        Assert.Equal(Personal, orphan.Attributes.Single(a => a.Name == "Note").Before!.Value.GetString());
        Assert.Equal(3, orphan.Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());
    }

    [Fact]
    public async Task Update_SavesTheBackupBeforeTheFirstChange()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(["backup", "ck", "import"], _order.Distinct());
        Assert.Equal("1.1.0", (await SingleSnapshot()).CkModelsAfter["Test"]);
    }

    [Fact]
    public async Task Update_ManySeedEntities_AreSplitIntoPartsAndReadBackComplete()
    {
        _options.MaxDocumentBytes = 50_000;
        _seeds[V2.FullName] = Enumerable.Range(0, 2000).Select(i => ($"rule-{i}", i + 1)).ToArray();
        foreach (var (key, threshold) in _seeds[V2.FullName])
        {
            GivenTenantEntity(key, threshold - 1);
        }

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        Assert.True(snapshot.PartCount > 1);
        Assert.Equal(snapshot.PartCount + 1, _backups.Count);
        Assert.Equal(2000, snapshot.Entities.Count);
        Assert.All(snapshot.Entities, e =>
        {
            var threshold = e.Attributes.Single(a => a.Name == "Threshold");
            Assert.Equal(threshold.Written!.Value.GetInt32() - 1, threshold.Before!.Value.GetInt32());
        });
        Assert.All(_backups, b => Assert.True(
            System.Text.Encoding.UTF8.GetByteCount(b.GetAttributeStringValueOrDefault("SnapshotJson")!) <= 50_000));
    }

    // ---- no backup, no update -------------------------------------------------------------------------

    [Fact]
    public async Task Update_BackupCannotBeSaved_ChangesNothing()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5), ("new", 7)];
        var entity = GivenTenantEntity("changed", 1);
        _failInsert = true;

        var result = await Update();

        Assert.False(result.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.Failed, result.SnapshotErrorCode);
        Assert.Empty(_order);
        Assert.Same(entity, Assert.Single(_tenant));
        Assert.Equal(1, entity.GetAttributeValueOrDefault<int>("Threshold"));
        Assert.Empty(_backups);
        A.CallTo(() => _history.AddEntryAsync(A<string>._, A<TenantBlueprintInfo>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Update_BackupTooLarge_IsNamedInThePreviewAndRunsOnlyWithTheOption()
    {
        _options.MaxTotalBytes = 100;
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);
        Assert.Contains(preview.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.SnapshotTooLarge);
        Assert.NotNull(preview.SnapshotError);

        var refused = await Update();
        Assert.False(refused.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.TooLarge, refused.SnapshotErrorCode);
        Assert.Contains("AllowWithoutSnapshot", Assert.Single(refused.Errors));
        Assert.Equal(1, entity.GetAttributeValueOrDefault<int>("Threshold"));

        var accepted = await Update(snapshot: BlueprintSnapshotMode.AllowWithout);
        Assert.True(accepted.Success, string.Join("; ", accepted.Errors));
        Assert.Null(accepted.SnapshotId);
        Assert.Contains(accepted.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        Assert.Equal(5, entity.GetAttributeValueOrDefault<int>("Threshold"));
    }

    [Fact]
    public async Task Update_WithoutARepository_IsRefusedInsteadOfRunningWithoutABackup()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        A.CallTo(() => _repositoryProvider.GetRepositoryAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<IRuntimeRepository?>(null));

        var result = await Update();

        Assert.False(result.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.Failed, result.SnapshotErrorCode);
        Assert.Empty(_order);
    }

    [Fact]
    public async Task Update_WithSnapshotOff_SaysThatThereIsNoWayBack()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        var result = await Update(snapshot: BlueprintSnapshotMode.Off);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(_backups);
        Assert.Equal(BlueprintIrreversibleCause.NoSnapshot, Assert.Single(result.Reversibility!.Reasons).Cause);
    }

    // ---- verdict ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Preview_CkMigrationWithSteps_IsNotReversible_BeforeAnythingChanges()
    {
        GivenCkModelUpdate(migratesData: true);
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        var reason = Assert.Single(preview.Reversibility!.Reasons);
        Assert.Equal((BlueprintIrreversibleCause.CkMigration, "Test"), (reason.Cause, reason.Subject));
        Assert.Contains("1.0.0 -> 1.1.0", reason.Message);
        Assert.Empty(_order);

        var result = await Update();
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Reversibility!.IsReversible);
        Assert.False((await SingleSnapshot()).Reversibility.IsReversible);
    }

    [Fact]
    public async Task Preview_CkUpdateWithoutSteps_IsReversible()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        Assert.True(preview.Reversibility!.IsReversible);
    }

    [Fact]
    public async Task Preview_PreviousVersionRejectsTheNewCkModel_IsNotReversible()
    {
        GivenCkModelUpdate(migratesData: false, acceptedByV1: "Test-[1.0,1.1)");
        _seeds[V2.FullName] = [("changed", 5)];

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, Ct);

        Assert.Equal(BlueprintIrreversibleCause.PreviousVersionRejectsCkModel, Assert.Single(preview.Reversibility!.Reasons).Cause);
    }

    [Fact]
    public async Task Preview_MigrationMode_IsNotReversible()
    {
        _seeds[V2.FullName] = [];

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Migration, Ct);

        Assert.Contains(preview.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.MigrationMode);
    }

    // ---- repeated updates, retention -----------------------------------------------------------------------

    [Fact]
    public async Task RepeatedUpdateAfterAFailure_KeepsTheValuesFromBeforeTheFirstAttempt()
    {
        _seeds[V2.FullName] = [("first", 5), ("second", 6), ("new", 7)];
        GivenTenantEntity("first", 1);
        GivenTenantEntity("second", 2);
        _failImport = true;
        Assert.False((await Update()).Success);
        Assert.Equal(BlueprintSnapshotState.Pending, (await SingleSnapshot()).State);
        _failImport = false;

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = (await Store.GetAsync(TenantId, result.SnapshotId!, Ct))!;
        int Before(string key) => snapshot.Entities.Single(e => e.WellKnownName == key).Attributes
            .Single(a => a.Name == "Threshold").Before!.Value.GetInt32();
        Assert.Equal((1, 2), (Before("first"), Before("second")));
    }

    [Fact]
    public async Task SecondUpdateInARow_HasItsOwnBackup_AndOldOnesArePruned()
    {
        _options.KeepPerBlueprint = 2;
        GivenTenantEntity("changed", 1);
        for (var threshold = 2; threshold <= 4; threshold++)
        {
            _seeds[V2.FullName] = [("changed", threshold)];
            Assert.True((await Update()).Success);
        }

        var snapshots = await Store.ListAsync(TenantId, "Shop", Ct);

        Assert.Equal(2, snapshots.Count);
        var before = new List<int>();
        foreach (var header in snapshots)
        {
            var snapshot = await Store.GetAsync(TenantId, header.Id, Ct);
            before.Add(snapshot!.Entities.Single().Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());
        }

        Assert.Equal([3, 2], before);
    }

    [Fact]
    public async Task Uninstall_DeletesTheBackupsOfTheBlueprint()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        Assert.True((await Update()).Success);
        Assert.NotEmpty(_backups);
        GivenInstalled(V2);

        var result = await CreateService().UninstallAsync(TenantId, "Shop", cascade: false, Ct);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(_backups);
    }

    // ---- install ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(BlueprintSnapshotMode.Off, 0)]
    [InlineData(BlueprintSnapshotMode.Required, 1)]
    public async Task InstallOverAnotherVersion_SavesABackupOnlyWhenAsked(BlueprintSnapshotMode mode, int expected)
    {
        _seeds[V1.FullName] = [("changed", 1)];
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        A.CallTo(() => _resolver.ResolveAsync(V2, A<CancellationToken>._)).Returns(new BlueprintResolutionResult
        {
            RootBlueprintId = V2, Success = true, InstallOrder = [Meta(V2)], Conflicts = [],
            DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
        });

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V2, new BlueprintApplyOptions { Snapshot = mode }, Ct);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(expected, (await Store.ListAsync(TenantId, "Shop", Ct)).Count);
        Assert.Equal(expected, result.Snapshots.Count);
    }

    // ---- protection --------------------------------------------------------------------------------------------

    [Fact]
    public async Task DeletedEntity_KeepsTheEncryptedSecretAsStored()
    {
        _seeds[V2.FullName] = [("kept", 1)];
        GivenTenantEntity("kept", 1);
        GivenTenantEntity("orphan", 3).SetAttributeValue("Token", AttributeValueTypesDto.Secret, RtSecretValue.Protected(Envelope));

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var token = (await SingleSnapshot()).Entities.Single(e => e.WellKnownName == "orphan")
            .Attributes.Single(a => a.Name == "Token");
        Assert.Equal(Envelope, token.Before!.Value.GetProperty("secretEnvelope").GetString());
        Assert.True(token.IsProtected);
        Assert.False(token.IsOmitted);
        Assert.Empty(result.NotRestorable);
        Assert.DoesNotContain(_serviceLog.Lines.Concat(_storeLog.Lines), l => l.Contains(Envelope));
    }

    [Fact]
    public async Task DeletedEntity_PlainTextSecret_IsNotSavedButNamedAsNotRestorable()
    {
        _seeds[V2.FullName] = [("kept", 1)];
        GivenTenantEntity("kept", 1);
        GivenTenantEntity("orphan", 3).SetAttributeValue("Token", AttributeValueTypesDto.Secret,
            RtSecretValue.LegacyPlaintext("hunter2"));

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, BlueprintUpdateMode.Full, Ct);
        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var named = Assert.Single(preview.NotRestorable);
        Assert.Equal(("orphan", "Token"), (named.EntityWellKnownName, named.AttributeName));
        Assert.Equal("Token", Assert.Single(result.NotRestorable).AttributeName);
        Assert.DoesNotContain(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains("hunter2"));
        Assert.DoesNotContain(preview.Warnings.Concat(result.Warnings).Concat(_serviceLog.Lines).Concat(_storeLog.Lines),
            l => l.Contains("hunter2"));
    }


    [Fact]
    public async Task SavedValues_AreNeverLogged()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1, Personal);

        Assert.True((await Update()).Success);

        Assert.Contains(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains(Personal));
        Assert.DoesNotContain(_serviceLog.Lines.Concat(_storeLog.Lines), l => l.Contains(Personal));
    }
}
