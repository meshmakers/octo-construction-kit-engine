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
using Meshmakers.Octo.Runtime.Contracts.StreamData;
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
    private static readonly RtCkId<CkTypeId> OtherType = new("Test-1.0.0/Other");
    /// <summary>Derived from Rule and stored in its collection.</summary>
    private static readonly RtCkId<CkTypeId> DerivedType = new("Test-1.0.0/DerivedRule");
    private static readonly RtCkId<CkTypeId> BackupType = new("System", "BlueprintBackup");
    private static readonly CkId<CkAttributeId> Threshold = new("Test-1.0.0/Threshold");
    private static readonly CkId<CkAttributeId> Note = new("Test-1.0.0/Note");
    private static readonly CkId<CkAttributeId> Token = new("Test-1.0.0/Token");
    private static readonly CkId<CkAttributeId> User = new("Test-1.0.0/User");
    private static readonly CkId<CkAttributeId> Password = new("Test-1.0.0/Password");
    private static readonly CkId<CkAttributeId> Login = new("Test-1.0.0/Login");
    private static readonly CkId<CkRecordId> Credential = new("Test-1.0.0/Credential");
    private static readonly CkId<CkAssociationRoleId> ParentRole = new("Test-1.0.0/Parent");
    private static readonly CkId<CkAssociationRoleId> RelatedRole = new("Test-1.0.0/Related");
    private static readonly RtCkId<CkTypeId> ArchiveType = new("System.StreamData-1.0.0/Archive");
    private static readonly CkId<CkAttributeId> ArchiveStatus = new("System.StreamData-1.0.0/Status");
    private static readonly CkId<CkAttributeId> ArchiveColumns = new("System.StreamData-1.0.0/Columns");
    private const string ColumnRecord = "System.StreamData-1.0.0/CkArchiveColumn";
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
    private readonly List<RtAssociation> _edges = [];
    private ICkMigrationContentProvider? _scripts;
    private IStreamDataTenantServicesProvider? _streamData;
    private Action<RtModelRootTcDto> _editSeed = _ => { };
    private Action _onCkInstall = () => { };
    private Func<Task> _onImport = () => Task.CompletedTask;
    private Action? _onNextInsert;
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
            A<CancellationToken>._)).Invokes(() =>
            {
                _order.Add("ck");
                _onCkInstall();
            });
        GivenInstalledCkModels(("Test", "1.0.0"));

        A.CallTo(() => _repository.TenantId).Returns(TenantId);
        A.CallTo(() => _repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
            .ReturnsLazily((RtCkId<CkTypeId> type) =>
                Task.FromResult(new RtEntity(type, OctoObjectId.GenerateNewId(), new Dictionary<string, object?>())));
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions options, int? _, int? _) =>
                Task.FromResult(Set(type.Equals(BackupType)
                    ? _backups.Where(b => HasName(b, options))
                    : _tenant.Where(t => IsOfType(t, type) && IsVisible(t, options)))));
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
            .ReturnsLazily((IOctoSession _, RtCkId<CkTypeId> type, IReadOnlyList<OctoObjectId> ids, RtEntityQueryOptions options,
                int? _, int? _) => Task.FromResult(Set((type.Equals(BackupType)
                    ? _backups
                    : _tenant.Where(t => IsOfType(t, type) && IsVisible(t, options))).Where(t => ids.Contains(t.RtId)))));
        A.CallTo(() => _repository.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtEntityId>>._,
                A<RtAssociationExtendedQueryOptions>._))
            .ReturnsLazily((IOctoSession _, IEnumerable<RtEntityId> origins, RtAssociationExtendedQueryOptions options) =>
            {
                // The repository matches the CK type of the origin exactly.
                var ids = origins.Select(o => (o.CkTypeId, o.RtId)).ToList();
                var byOrigin = A.Fake<IMultipleOriginResultSet<RtAssociation>>();
                A.CallTo(() => byOrigin.Values).Returns([EdgeSet(_edges.Where(e => ids.Contains((e.OriginCkTypeId, e.OriginRtId)) && e.AssociationRoleId!.Equals(options.RoleId)))]);
                return Task.FromResult(byOrigin);
            });
        A.CallTo(() => _repository.GetRtAssociationsAsync(A<IOctoSession>._, A<RtEntityId>._,
                A<RtAssociationExtendedQueryOptions>._))
            .ReturnsLazily((IOctoSession _, RtEntityId entity, RtAssociationExtendedQueryOptions _) => Task.FromResult(
                EdgeSet(_edges.Where(e => e.OriginRtId.Equals(entity.RtId) || e.TargetRtId.Equals(entity.RtId)))));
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
                    if (Interlocked.Exchange(ref _onNextInsert, null) is { } onInsert)
                    {
                        onInsert();
                    }

                    if (_failInsert)
                    {
                        throw new InvalidOperationException("store down");
                    }

                    if (_backups.Any(b => b.RtId.Equals(entity.RtId)))
                    {
                        throw new InvalidOperationException("duplicate key");
                    }

                    inserted.Add(entity);
                });
            A.CallTo(() => session.CommitTransactionAsync()).Invokes(() =>
            {
                if (inserted.Any(e => !NameOf(e).EndsWith("#lock", StringComparison.Ordinal)))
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
            .ReturnsLazily(async (IRuntimeRepository _, RtModelRootTcDto root, ImportStrategy _, CancellationToken? _,
                RtImportBlankingPolicy _, IReadOnlyCollection<RtImportBlankingConfirmation>? _) =>
            {
                await _onImport();
                Import(root);
            });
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
        streamDataServices: _streamData, snapshotStore: Store, snapshotOptions: Options.Create(_options),
        ckCatalogService: _ckCatalog, migrationContentProvider: _scripts);

    /// <summary>A query for a type also returns the entities of its derived types.</summary>
    private static bool IsOfType(RtEntity entity, RtCkId<CkTypeId> type) =>
        entity.CkTypeId!.Equals(type) || (type.Equals(RuleType) && entity.CkTypeId.Equals(DerivedType))
        // The collection root of the CK graph is named without the model version.
        || (type.Equals(new CkId<CkTypeId>("Test-1.0.0/Rule").ToRtCkId())
            && (entity.CkTypeId.Equals(RuleType) || entity.CkTypeId.Equals(DerivedType)));

    /// <summary>As the repository: an archived entity is returned only when the query asks for archived ones.</summary>
    private static bool IsVisible(RtEntity entity, RtEntityQueryOptions options) =>
        entity.RtState != RtState.Archived || options.GlobalFilter?.IncludeArchived == true;

    private static string NameOf(RtEntity backup) => backup.GetAttributeStringValueOrDefault("BlueprintName")!;

    private static bool HasName(RtEntity backup, RtEntityQueryOptions options)
    {
        var filter = Assert.Single(options.FieldFilters!);
        return filter.Operator == FieldFilterOperator.Equals
            ? NameOf(backup) == (string)filter.ComparisonValue!
            : System.Text.RegularExpressions.Regex.IsMatch(NameOf(backup), (string)filter.ComparisonValue!);
    }

    private static IResultSet<RtAssociation> EdgeSet(IEnumerable<RtAssociation> edges)
    {
        var set = A.Fake<IResultSet<RtAssociation>>();
        A.CallTo(() => set.Items).Returns(edges.ToList());
        return set;
    }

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

    private Task<BlueprintUpdatePreview> Preview(BlueprintUpdateMode mode,
        BlueprintSnapshotMode snapshot = BlueprintSnapshotMode.AllowWithout) =>
        CreateService().PreviewUpdateAsync(TenantId, V2, mode, new BlueprintUpdateOptions { Snapshot = snapshot }, Ct);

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

    private RtModelRootTcDto BuildSeed((string Key, int Threshold)[] specs)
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

        _editSeed(root);
        return root;
    }

    /// <summary>The upsert by rtId; with <see cref="_failImport" /> it stops after the first entity.</summary>
    private void Import(RtModelRootTcDto root)
    {
        _order.Add("import");
        foreach (var dto in root.Entities)
        {
            var stored = _tenant.FirstOrDefault(t => t.RtId.Equals(dto.RtId) && t.CkTypeId!.Equals(dto.CkTypeId));
            if (stored == null)
            {
                stored = new RtEntity(dto.CkTypeId, dto.RtId, new Dictionary<string, object?>()) { RtWellKnownName = dto.RtWellKnownName };
                _tenant.Add(stored);
            }

            // The bulk import writes the state of the seed: an archived entity is active again afterwards.
            stored.RtState = dto.RtState ?? RtState.Active;
            if (!dto.CkTypeId.Equals(RuleType))
            {
                continue;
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

    private void GivenRuleTypeKnown(CkTypeAttributeGraph? additional = null)
    {
        var attributes = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
        {
            [Threshold] = Attribute(Threshold, AttributeValueTypesDto.Integer),
            [Note] = Attribute(Note, AttributeValueTypesDto.String),
            [Token] = Attribute(Token, AttributeValueTypesDto.Secret)
        };
        if (additional != null)
        {
            attributes[additional.CkAttributeId] = additional;
        }

        var rule = new CkId<CkTypeId>("Test-1.0.0/Rule");
        var outbound = new CkGraphAssociationInheritance(
        [
            new CkTypeAssociationGraph("parent", MultiplicitiesDto.ZeroOrOne, ParentRole, rule, rule, null),
            new CkTypeAssociationGraph("related", MultiplicitiesDto.N, RelatedRole, rule, rule, null)
        ], []);
        var graph = new CkTypeGraph(new CkId<CkTypeId>("Test-1.0.0/Rule"), isAbstract: false, isFinal: false,
            isCollectionRoot: false, baseTypes: [new CkGraphTypeInheritance(new CkId<CkTypeId>("Test-1.0.0/Rule"), new CkId<CkTypeId>("Test-1.0.0/Other"), 0)],
            derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null,
            derivedTypes: [], definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([], new CkGraphAssociationInheritance(), outbound), description: "test", enableChangeStreamPreAndPostImages: false);
        CkTypeGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, OtherType, out ignored)).Returns(true)
            .AssignsOutAndRefParameters(graph);
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, RuleType, out ignored)).Returns(true)
            .AssignsOutAndRefParameters(graph);
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, DerivedType, out ignored)).Returns(true)
            .AssignsOutAndRefParameters(new CkTypeGraph(new CkId<CkTypeId>("Test-1.0.0/DerivedRule"), isAbstract: false,
                isFinal: false, isCollectionRoot: false, baseTypes: [new CkGraphTypeInheritance(
                    new CkId<CkTypeId>("Test-1.0.0/DerivedRule"), rule, 0)], derivedFromCkTypeId: rule,
                definingCollectionRootCkTypeId: rule, derivedTypes: [], definedAttributes: [], allAttributes: attributes,
                indexes: [], associations: new CkGraphDirectedAssociations([], new CkGraphAssociationInheritance(), outbound),
                description: "test", enableChangeStreamPreAndPostImages: false));
    }

    /// <summary>An archive type of the stream data model, so ArchiveDefinitionGuard treats its entities as archives.</summary>
    private void GivenArchiveTypeKnown()
    {
        var attributes = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
        {
            [ArchiveStatus] = Attribute(ArchiveStatus, AttributeValueTypesDto.Integer),
            [ArchiveColumns] = Attribute(ArchiveColumns, AttributeValueTypesDto.RecordArray)
        };
        var graph = new CkTypeGraph(new CkId<CkTypeId>("System.StreamData-1.0.0/Archive"), isAbstract: false, isFinal: false,
            isCollectionRoot: true, baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null,
            derivedTypes: [], definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([], new CkGraphAssociationInheritance(), new CkGraphAssociationInheritance()),
            description: "archive", enableChangeStreamPreAndPostImages: false);
        CkTypeGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkType(A<string>._, ArchiveType, out ignored)).Returns(true)
            .AssignsOutAndRefParameters(graph);
    }

    /// <summary>The column record with one member of the archive lifecycle (the version of a computed column).</summary>
    private void GivenColumnRecordKnown()
    {
        var path = new CkId<CkAttributeId>($"{ColumnRecord}.Path");
        var version = new CkId<CkAttributeId>($"{ColumnRecord}.ComputedVersion");
        CkTypeAttributeGraph Member(CkId<CkAttributeId> id, string name, AttributeValueTypesDto type,
            AttributeOwnershipDto ownership) => new(id,
            new CkTypeAttributeDto { CkAttributeId = id, AttributeName = name, IsOptional = true },
            new CkAttributeGraph(id, new CkAttributeDto { AttributeId = id.ElementId.Name, ValueType = type, Ownership = ownership }));
        var record = new CkRecordGraph(new CkId<CkRecordId>(ColumnRecord), false, false, [], null, [], [],
            new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
            {
                [path] = Member(path, "Path", AttributeValueTypesDto.String, AttributeOwnershipDto.SeedOwned),
                [version] = Member(version, "ComputedVersion", AttributeValueTypesDto.Int, AttributeOwnershipDto.RuntimeState)
            }, "column");
        CkRecordGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkRecord(A<string>._, record.CkRecordId.ToRtCkId(), out ignored)).Returns(true)
            .AssignsOutAndRefParameters(record);
        A.CallTo(() => _cache.GetRtCkRecord(A<string>._, record.CkRecordId.ToRtCkId())).Returns(record);
    }

    /// <summary>A column of an archive that stores the value of <paramref name="path" />.</summary>
    private static RtRecordTcDto Column(string path) => new()
    {
        CkRecordId = new CkId<CkRecordId>(ColumnRecord).ToRtCkId(),
        Attributes = [new RtAttributeTcDto { Id = new CkId<CkAttributeId>($"{ColumnRecord}.Path").ToRtCkId(), Value = path }]
    };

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

    [Theory]
    [InlineData(BlueprintUpdateMode.Merge)]
    [InlineData(BlueprintUpdateMode.Full)]
    public async Task Update_TenantWithoutStreamData_SavesTheBackupWithoutTheLeftOutArchives(BlueprintUpdateMode mode)
    {
        _streamData = A.Fake<IStreamDataTenantServicesProvider>();
        A.CallTo(() => _streamData.GetAsync(TenantId, A<CancellationToken>._))
            .Returns(Task.FromResult<StreamDataTenantServices?>(new StreamDataTenantServices(false, null, null, null, null)));
        _ckDependencies[V1.FullName] = [new("System.StreamData-[1.2,2.0)"), new("Test-[1.0,2.0)")];
        _ckDependencies[V2.FullName] = [new("System.StreamData-[1.13,2.0)"), new("Test-[1.0,2.0)")];
        A.CallTo(() => _repository.GetRtEntitiesByTypeAsync(A<IOctoSession>._, ArchiveType, A<RtEntityQueryOptions>._,
            A<int?>._, A<int?>._)).Throws(() => new InvalidOperationException("unknown type"));
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, ArchiveType, A<IReadOnlyList<OctoObjectId>>._,
            A<RtEntityQueryOptions>._, A<int?>._, A<int?>._)).Throws(() => new InvalidOperationException("unknown type"));
        _seeds[V2.FullName] = [("changed", 5)];
        _editSeed = root => root.Entities.Add(new RtEntityTcDto
        {
            RtId = IdOf("archive"), CkTypeId = ArchiveType, RtWellKnownName = "archive"
        });
        GivenTenantEntity("changed", 1);

        var preview = await Preview(mode, BlueprintSnapshotMode.Required);
        var result = await Update(mode);

        Assert.Null(preview.SnapshotError);
        Assert.True(preview.Reversibility!.IsReversible);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Reversibility!.IsReversible);
        var snapshot = await SingleSnapshot();
        Assert.Equal(BlueprintSnapshotState.Completed, snapshot.State);
        Assert.Equal("changed", Assert.Single(snapshot.Entities).WellKnownName);
        Assert.DoesNotContain("System.StreamData", snapshot.CkModelsAfter.Keys);
        Assert.Equal(IdOf("archive").ToString(), Assert.Single(result.ArchiveActivations).ArchiveRtId);
    }

    [Fact]
    public async Task Update_OverAnEntityTheTenantArchived_SavesItsValuesAndState()
    {
        // The bulk import writes over an archived seed entity and makes it active again; the backup must hold what it was.
        _seeds[V2.FullName] = [("archived", 5), ("active", 6)];
        GivenTenantEntity("archived", 1, Personal).RtState = RtState.Archived;
        GivenTenantEntity("active", 2);

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal(RtState.Active, _tenant.Single(e => e.RtWellKnownName == "archived").RtState);
        var snapshot = await SingleSnapshot();
        var archived = snapshot.Entities.Single(e => e.WellKnownName == "archived");
        Assert.Equal(BlueprintSnapshotAction.Changed, archived.Action);
        var threshold = archived.Attributes.Single(a => a.Name == "Threshold");
        Assert.Equal((1, 5), (threshold.Before!.Value.GetInt32(), threshold.Written!.Value.GetInt32()));
        Assert.Equal(V1.FullName, archived.Attributes.Single(a => a.Name == "RtBlueprintSource").Before!.Value.GetString());
        Assert.Equal(RtState.Archived, archived.StateBefore);
        Assert.Null(snapshot.Entities.Single(e => e.WellKnownName == "active").StateBefore);
    }

    [Fact]
    public async Task RepeatedUpdate_AfterAFailureOverAnArchivedEntity_KeepsTheStateFromBeforeTheFirstAttempt()
    {
        _seeds[V2.FullName] = [("archived", 5), ("second", 6)];
        GivenTenantEntity("archived", 1).RtState = RtState.Archived;
        GivenTenantEntity("second", 2);
        _failImport = true;
        Assert.False((await Update()).Success);
        // The failed attempt wrote the first entity and made it active.
        Assert.Equal(RtState.Active, _tenant.Single(e => e.RtWellKnownName == "archived").RtState);
        _failImport = false;

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = (await Store.GetAsync(TenantId, result.SnapshotId!, Ct))!;
        var archived = snapshot.Entities.Single(e => e.WellKnownName == "archived");
        Assert.Equal(RtState.Archived, archived.StateBefore);
        Assert.Equal(1, archived.Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());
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

        var preview = await Preview(BlueprintUpdateMode.Merge);
        Assert.Contains(preview.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.SnapshotTooLarge);
        Assert.NotNull(preview.SnapshotError);

        var refused = await Update();
        Assert.False(refused.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.TooLarge, refused.SnapshotErrorCode);
        Assert.Contains("Snapshot = AllowWithout;", Assert.Single(refused.Errors));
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

    /// <summary>The default: nothing is saved, reserved or logged, the preview says it, and the update does what it did before.</summary>
    [Theory]
    [InlineData(BlueprintUpdateMode.Safe)]
    [InlineData(BlueprintUpdateMode.Merge)]
    [InlineData(BlueprintUpdateMode.Full)]
    public async Task ByDefault_NoBackupIsTaken_AndThePreviewSaysSo(BlueprintUpdateMode mode)
    {
        Assert.Equal(BlueprintSnapshotMode.Off, new BlueprintUpdateOptions().Snapshot);
        _seeds[V2.FullName] = [("changed", 5), ("new", 1)];
        var entity = GivenTenantEntity("changed", 1);
        GivenTenantEntity("orphan", 3);
        BlueprintUpdateResult? second = null;
        _onImport = async () =>
        {
            _onImport = () => Task.CompletedTask;
            second = await CreateService().ApplyUpdateAsync(TenantId, V2, mode, null, Ct);
        };

        var preview = await CreateService().PreviewUpdateAsync(TenantId, V2, mode, Ct);
        var dryRun = await CreateService().ApplyUpdateAsync(TenantId, V2, mode, new BlueprintUpdateOptions { DryRun = true }, Ct);
        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, mode, null, Ct);

        foreach (var verdict in new[] { preview.Reversibility, dryRun.Reversibility, result.Reversibility })
        {
            Assert.False(verdict!.IsReversible);
            Assert.Equal(BlueprintIrreversibleCause.NoSnapshot, Assert.Single(verdict.Reasons).Cause);
        }

        Assert.Single(preview.Warnings, w => w.StartsWith("No backup, no way back", StringComparison.Ordinal));
        Assert.Single(dryRun.Warnings, w => w.StartsWith("No backup, no way back", StringComparison.Ordinal));
        Assert.Null(preview.SnapshotError);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(second!.Success, "without a backup updates do not exclude each other, as before");
        Assert.Null(result.SnapshotId);
        Assert.DoesNotContain(result.Warnings.Concat(_serviceLog.Lines), l => l.Contains("No backup"));
        Assert.Empty(_backups);
        Assert.Empty(_storeLog.Lines);
        Assert.Equal(mode == BlueprintUpdateMode.Safe ? 1 : 5, entity.GetAttributeValueOrDefault<int>("Threshold"));
    }

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task SwitchedOn_ABackupIsTaken_AndThePreviewSaysThatTheUpdateCanBeUndone(BlueprintSnapshotMode snapshot)
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        var preview = await Preview(BlueprintUpdateMode.Merge, snapshot);
        var result = await Update(snapshot: snapshot);

        Assert.True(preview.Reversibility!.IsReversible);
        Assert.DoesNotContain(preview.Warnings, w => w.Contains("No backup"));
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Reversibility!.IsReversible);
        Assert.Equal((await SingleSnapshot()).Id, result.SnapshotId);
    }

    // ---- verdict ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Preview_CkMigrationWithSteps_IsNotReversible_BeforeAnythingChanges()
    {
        GivenCkModelUpdate(migratesData: true);
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        var preview = await Preview(BlueprintUpdateMode.Merge);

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

        var preview = await Preview(BlueprintUpdateMode.Merge);

        Assert.True(preview.Reversibility!.IsReversible);
    }

    [Fact]
    public async Task Preview_PreviousVersionRejectsTheNewCkModel_IsNotReversible()
    {
        GivenCkModelUpdate(migratesData: false, acceptedByV1: "Test-[1.0,1.1)");
        _seeds[V2.FullName] = [("changed", 5)];

        var preview = await Preview(BlueprintUpdateMode.Merge);

        Assert.Equal(BlueprintIrreversibleCause.PreviousVersionRejectsCkModel, Assert.Single(preview.Reversibility!.Reasons).Cause);
    }

    [Fact]
    public async Task Preview_MigrationMode_IsNotReversible()
    {
        _seeds[V2.FullName] = [];

        var preview = await Preview(BlueprintUpdateMode.Migration);

        Assert.Contains(preview.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.MigrationMode);
    }

    [Theory]
    // An activated archive takes the new column into its table; it cannot be removed again.
    [InlineData(CkArchiveStatus.Activated, "adds the column(s) b to archive 'meters'")]
    // A disabled archive that had a table refuses the addition: the change cannot be applied either.
    [InlineData(CkArchiveStatus.Disabled, "The change of archive 'meters' cannot be applied")]
    public async Task ArchiveWithATable_GetsANewColumn_IsNotReversible_InPreviewAndResult(CkArchiveStatus status,
        string message)
    {
        GivenArchiveTypeKnown();
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        var archive = new RtEntity(ArchiveType, IdOf("meters"), new Dictionary<string, object?>
        {
            ["RtBlueprintSource"] = V1.FullName, ["RtBlueprintLocked"] = true, ["Status"] = (int)status,
            ["FirstActivatedAt"] = DateTime.UtcNow.AddDays(-1), ["Columns"] = new List<object?> { Column("a") }
        }) { RtWellKnownName = "meters" };
        _tenant.Add(archive);
        _editSeed = root => root.Entities.Add(new RtEntityTcDto
        {
            RtId = archive.RtId, CkTypeId = ArchiveType, RtWellKnownName = "meters",
            Attributes =
            [
                new RtAttributeTcDto { Id = ArchiveStatus.ToRtCkId(), Value = (int)status },
                new RtAttributeTcDto { Id = ArchiveColumns.ToRtCkId(), Value = new List<object?> { Column("a"), Column("b") } }
            ]
        });

        var preview = await Preview(BlueprintUpdateMode.Merge, BlueprintSnapshotMode.Required);
        var result = await Update();

        Assert.False(preview.Reversibility!.IsReversible);
        var previewReason = Assert.Single(preview.Reversibility.Reasons);
        Assert.Equal((BlueprintIrreversibleCause.ArchiveChange, "meters"), (previewReason.Cause, previewReason.Subject));
        Assert.Contains(message, previewReason.Message);
        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.False(result.Reversibility!.IsReversible);
        var resultReason = Assert.Single(result.Reversibility.Reasons);
        Assert.Equal((BlueprintIrreversibleCause.ArchiveChange, "meters", previewReason.Message),
            (resultReason.Cause, resultReason.Subject, resultReason.Message));
        Assert.Equal(result.SnapshotId, (await SingleSnapshot()).Id);
        Assert.False((await SingleSnapshot()).Reversibility.IsReversible);
    }

    [Fact]
    public async Task ArchiveWithoutATable_GetsANewColumn_StaysReversible()
    {
        GivenArchiveTypeKnown();
        _seeds[V2.FullName] = [];
        var archive = new RtEntity(ArchiveType, IdOf("meters"), new Dictionary<string, object?>
        {
            ["RtBlueprintSource"] = V1.FullName, ["RtBlueprintLocked"] = true, ["Status"] = (int)CkArchiveStatus.Created,
            ["Columns"] = new List<object?> { Column("a") }
        }) { RtWellKnownName = "meters" };
        _tenant.Add(archive);
        _editSeed = root => root.Entities.Add(new RtEntityTcDto
        {
            RtId = archive.RtId, CkTypeId = ArchiveType, RtWellKnownName = "meters",
            Attributes =
            [
                new RtAttributeTcDto { Id = ArchiveStatus.ToRtCkId(), Value = (int)CkArchiveStatus.Created },
                new RtAttributeTcDto { Id = ArchiveColumns.ToRtCkId(), Value = new List<object?> { Column("a"), Column("b") } }
            ]
        });

        var preview = await Preview(BlueprintUpdateMode.Merge, BlueprintSnapshotMode.Required);

        Assert.True(preview.Reversibility!.IsReversible,
            string.Join("; ", preview.Reversibility.Reasons.Select(r => r.Message)));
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

        var preview = await Preview(BlueprintUpdateMode.Full);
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

    // ---- AllowWithout: without a backup the update runs and says so ------------------------------------------------

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task Update_OverwrittenValuesCannotBeRead_OnlyRequiredStopsIt(BlueprintSnapshotMode mode)
    {
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        A.CallTo(() => _repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, RuleType, A<IReadOnlyList<OctoObjectId>>._,
            A<RtEntityQueryOptions>._, A<int?>._, A<int?>._)).Throws(new InvalidOperationException($"cannot read {Personal}"));
        var options = new BlueprintUpdateOptions { Snapshot = mode };

        var preview = await Preview(BlueprintUpdateMode.Merge);
        Assert.False(preview.Reversibility!.IsReversible);
        Assert.Contains(preview.Warnings, w => w.StartsWith("No backup, no way back", StringComparison.Ordinal));

        _serviceLog.Lines.Clear();
        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge, options, Ct);

        Assert.Equal(mode == BlueprintSnapshotMode.AllowWithout, result.Success);
        Assert.Null(result.SnapshotId);
        Assert.Empty(_backups);
        Assert.Contains(result.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        Assert.DoesNotContain(preview.Warnings.Concat(result.Warnings).Concat(result.Errors), l => l.Contains(Personal));
        if (mode == BlueprintSnapshotMode.AllowWithout)
        {
            Assert.Equal(5, entity.GetAttributeValueOrDefault<int>("Threshold"));
            Assert.Contains(result.Warnings, w => w.StartsWith("No backup, no way back", StringComparison.Ordinal));
            var line = Assert.Single(_serviceLog.Lines, l => l.StartsWith("No backup, no way back", StringComparison.Ordinal));
            Assert.Contains("Shop", line);
            Assert.Contains(TenantId, line);
            Assert.DoesNotContain(Personal, line);
        }
        else
        {
            Assert.Equal(1, entity.GetAttributeValueOrDefault<int>("Threshold"));
            Assert.Equal(BlueprintSnapshotErrorCodes.Failed, result.SnapshotErrorCode);
        }
    }

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task Update_BackupCannotBeSaved_OnlyRequiredStopsIt(BlueprintSnapshotMode mode)
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        _failInsert = true;

        var result = await Update(snapshot: mode);

        Assert.Equal(mode == BlueprintSnapshotMode.AllowWithout, result.Success);
        Assert.False(result.Reversibility!.IsReversible);
        Assert.Equal(mode == BlueprintSnapshotMode.AllowWithout ? ["import"] : [], _order);
    }

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task Update_BackupCannotBeCompleted_NeverLeavesAnIncompleteOneThatLooksReversible(BlueprintSnapshotMode mode)
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        _onCkInstall = () =>
        {
            // Somebody edits the entity meanwhile, and the completed backup does not fit any more.
            entity.SetAttributeValue("Threshold", AttributeValueTypesDto.Integer, 3);
            _options.MaxTotalBytes = 100;
        };

        var result = await Update(snapshot: mode);

        var snapshot = await SingleSnapshot();
        Assert.False(result.Reversibility!.IsReversible);
        if (mode == BlueprintSnapshotMode.Required)
        {
            Assert.False(result.Success);
            Assert.Equal(BlueprintSnapshotErrorCodes.TooLarge, result.SnapshotErrorCode);
            // The error names the option as the API takes it.
            Assert.Contains(result.Errors, e => e.Contains("option Snapshot = AllowWithout;", StringComparison.Ordinal));
            Assert.DoesNotContain(result.Errors, e => e.Contains("AllowWithoutSnapshot", StringComparison.Ordinal));
            Assert.DoesNotContain("import", _order);
            Assert.Equal(BlueprintSnapshotState.Pending, snapshot.State);
            return;
        }

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty(snapshot.Entities);
        Assert.Contains(snapshot.Reversibility.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        Assert.Contains(_serviceLog.Lines, l => l.StartsWith("No backup, no way back", StringComparison.Ordinal));
    }

    // ---- one update at a time ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task SecondUpdateWhileOneRuns_IsRefused_AndTheBackupOfTheFirstStaysWhole(BlueprintSnapshotMode mode)
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        BlueprintUpdateResult? second = null;
        _onImport = async () =>
        {
            _onImport = () => Task.CompletedTask;
            second = await Update(snapshot: mode);
        };

        var first = await Update(snapshot: mode);

        Assert.True(first.Success, string.Join("; ", first.Errors));
        Assert.False(second!.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.Running, second.SnapshotErrorCode);
        Assert.Single(_order, o => o == "import");
        var snapshot = await SingleSnapshot();
        Assert.Equal(first.SnapshotId, snapshot.Id);
        Assert.Equal(1, snapshot.Entities.Single().Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());

        Assert.True((await Update(snapshot: mode)).Success, "the reservation ended with the first update");
    }

    [Fact]
    public async Task UpdateThatLostItsReservation_StopsBeforeItWrites()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        _onCkInstall = () => SetLock("other", DateTime.UtcNow.AddMinutes(5));

        var result = await Update();

        Assert.False(result.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.Running, result.SnapshotErrorCode);
        Assert.Equal(1, entity.GetAttributeValueOrDefault<int>("Threshold"));
        Assert.Contains(_backups, b => NameOf(b) == "Shop#lock");
    }

    [Fact]
    public async Task ReservationOfACrashedUpdate_EndsByItself()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        Assert.NotNull(await Store.TryLockAsync(TenantId, "Shop", Ct));
        Assert.Equal(BlueprintSnapshotErrorCodes.Running, (await Update()).SnapshotErrorCode);
        SetLock("crashed", DateTime.UtcNow.AddMinutes(-1));

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(_backups, b => NameOf(b) == "Shop#lock");
    }

    private void SetLock(string token, DateTime until) =>
        _backups.Single(b => NameOf(b) == "Shop#lock").SetAttributeValue("SnapshotJson", AttributeValueTypesDto.String,
            $$"""{"lockToken":"{{token}}","lockedUntil":"{{until:O}}"}""");

    // ---- associations --------------------------------------------------------------------------------------------------

    private static RtAssociation Edge(CkId<CkAssociationRoleId> role, string origin, string target) =>
        new(role.ToRtCkId(), OctoObjectId.GenerateNewId(), new Dictionary<string, object?>())
        {
            OriginRtId = IdOf(origin), OriginCkTypeId = RuleType, TargetRtId = IdOf(target), TargetCkTypeId = RuleType
        };

    private static RtAssociationTcDto SeedEdge(CkId<CkAssociationRoleId> role, string target) =>
        new() { RoleId = role.ToRtCkId(), TargetRtId = IdOf(target), TargetCkTypeId = RuleType };

    [Fact]
    public async Task FullUpdate_SavesAddedReplacedAndDeletedAssociations()
    {
        _seeds[V2.FullName] = [("child", 1), ("a", 1), ("b", 1)];
        foreach (var key in new[] { "child", "a", "b", "orphan" })
        {
            GivenTenantEntity(key, 1);
        }

        _edges.Add(Edge(ParentRole, "child", "a"));
        _edges.Add(Edge(RelatedRole, "child", "a"));
        _edges.Add(Edge(RelatedRole, "child", "orphan"));
        _editSeed = root => root.Entities.Single(e => e.RtWellKnownName == "child").Associations =
        [
            SeedEdge(ParentRole, "b"), SeedEdge(RelatedRole, "a"), SeedEdge(RelatedRole, "b")
        ];

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        List<(string Role, string Target, bool Before, bool After)> EdgesOf(string key) => snapshot.Entities
            .Single(e => e.WellKnownName == key).Associations
            .Select(a => (a.RoleId, a.TargetRtId, a.ExistedBefore, a.ExistsAfter)).Order().ToList();
        string parent = ParentRole.ToRtCkId().ToString(), related = RelatedRole.ToRtCkId().ToString();

        // The to-one edge is replaced, the to-many edge is added; the unchanged edge to "a" is not listed.
        Assert.Equal(new List<(string, string, bool, bool)>
        {
            (parent, IdOf("b").ToString()!, false, true), (parent, IdOf("a").ToString()!, true, false),
            (related, IdOf("b").ToString()!, false, true)
        }.Order(), EdgesOf("child"));
        Assert.Equal([(related, IdOf("orphan").ToString()!, true, false)], EdgesOf("orphan"));
        Assert.Empty(EdgesOf("a"));
    }

    /// <summary>
    /// The import finds a stored association by role and ids. A seed may name a base type for an end that is stored with its
    /// concrete type; such an association is not new, and a rollback must not delete it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AssociationStoredWithAnotherCkType_IsNotSavedAsAdded(bool otherOriginType)
    {
        _seeds[V2.FullName] = [("child", 5), ("a", 1)];
        GivenTenantEntity("child", 1);
        GivenTenantEntity("a", 1);
        foreach (var role in new[] { ParentRole, RelatedRole })
        {
            var stored = Edge(role, "child", "a");
            if (otherOriginType)
            {
                // A base type of the entity, see GivenRuleTypeKnown.
                stored.OriginCkTypeId = new CkId<CkTypeId>("Test-1.0.0/Other").ToRtCkId();
            }
            else
            {
                stored.TargetCkTypeId = OtherType;
            }

            _edges.Add(stored);
        }

        _editSeed = root => root.Entities.Single(e => e.RtWellKnownName == "child").Associations =
            [SeedEdge(ParentRole, "a"), SeedEdge(RelatedRole, "a")];

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Empty((await SingleSnapshot()).Entities.Single(e => e.WellKnownName == "child").Associations);
    }

    // ---- values the tenant owns ----------------------------------------------------------------------------------------

    [Theory]
    [InlineData(AttributeOwnershipDto.RuntimeState)]
    [InlineData(AttributeOwnershipDto.TenantOwned)]
    public async Task FirstValueOfAnAttributeTheTenantOwns_IsSaved_AndAnExistingOneIsNotListed(AttributeOwnershipDto ownership)
    {
        GivenRuleTypeKnown(new CkTypeAttributeGraph(User,
            new CkTypeAttributeDto { CkAttributeId = User, AttributeName = "User", IsOptional = true, Ownership = ownership },
            new CkAttributeGraph(User, new CkAttributeDto { AttributeId = "User", ValueType = AttributeValueTypesDto.String })));
        _seeds[V2.FullName] = [("empty", 1), ("filled", 1)];
        GivenTenantEntity("empty", 1);
        GivenTenantEntity("filled", 1).SetAttributeValue("User", AttributeValueTypesDto.String, "of the tenant");
        _editSeed = root => root.Entities.ForEach(e =>
            e.Attributes.Add(new RtAttributeTcDto { Id = User.ToRtCkId(), Value = "seeded" }));

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        var written = snapshot.Entities.Single(e => e.WellKnownName == "empty").Attributes.Single(a => a.Name == "User");
        Assert.Equal((false, "seeded"), (written.HadValue, written.Written!.Value.GetString()));
        // The import keeps the value of the tenant, so there is nothing to go back to.
        Assert.DoesNotContain(snapshot.Entities.Single(e => e.WellKnownName == "filled").Attributes, a => a.Name == "User");
    }

    [Fact]
    public async Task RuntimeStateOfAnArchivedEntity_IsSaved_BecauseTheImportOverwritesIt()
    {
        GivenRuleTypeKnown(new CkTypeAttributeGraph(User,
            new CkTypeAttributeDto { CkAttributeId = User, AttributeName = "User", IsOptional = true, Ownership = AttributeOwnershipDto.RuntimeState },
            new CkAttributeGraph(User, new CkAttributeDto { AttributeId = "User", ValueType = AttributeValueTypesDto.String })));
        _seeds[V2.FullName] = [("replaced", 1), ("cleared", 1), ("first", 1), ("active", 1)];
        foreach (var key in new[] { "replaced", "cleared", "first" })
        {
            GivenTenantEntity(key, 1).RtState = RtState.Archived;
        }

        GivenTenantEntity("active", 1);
        foreach (var entity in _tenant.Where(e => e.RtWellKnownName != "first"))
        {
            entity.SetAttributeValue("User", AttributeValueTypesDto.String, "Deployed");
        }

        _editSeed = root =>
        {
            foreach (var entity in root.Entities.Where(e => e.RtWellKnownName != "cleared"))
            {
                entity.Attributes.Add(new RtAttributeTcDto { Id = User.ToRtCkId(), Value = "Undeployed" });
            }
        };

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Reversibility!.IsReversible);
        var snapshot = await SingleSnapshot();
        BlueprintSnapshotAttribute[] Saved(string key) =>
            snapshot.Entities.Single(e => e.WellKnownName == key).Attributes.Where(a => a.Name == "User").ToArray();
        var replaced = Assert.Single(Saved("replaced"));
        Assert.Equal((true, "Deployed", "Undeployed"),
            (replaced.HadValue, replaced.Before!.Value.GetString(), replaced.Written!.Value.GetString()));
        var cleared = Assert.Single(Saved("cleared"));
        Assert.Equal((true, "Deployed"), (cleared.HadValue, cleared.Before!.Value.GetString()));
        Assert.Null(cleared.Written);
        var first = Assert.Single(Saved("first"));
        Assert.Equal((false, "Undeployed"), (first.HadValue, first.Written!.Value.GetString()));
        Assert.Empty(Saved("active"));
    }

    [Theory]
    [InlineData(RtState.Archived, true)]
    [InlineData(RtState.Active, false)]
    public async Task RuntimeMembersOfAnArchiveColumn_AreSavedOnlyForADeletedArchive(RtState state, bool saved)
    {
        GivenArchiveTypeKnown();
        GivenColumnRecordKnown();
        _seeds[V2.FullName] = [];
        var column = new RtRecord { CkRecordId = new CkId<CkRecordId>(ColumnRecord).ToRtCkId() };
        column.SetAttributeRawValue("Path", "a");
        column.SetAttributeRawValue("ComputedVersion", 3);
        var archive = new RtEntity(ArchiveType, IdOf("meters"), new Dictionary<string, object?>
        {
            ["RtBlueprintSource"] = V1.FullName, ["RtBlueprintLocked"] = true, ["Status"] = (int)CkArchiveStatus.Activated,
            ["Columns"] = new List<RtRecord> { column }
        }) { RtWellKnownName = "meters", RtState = state };
        _tenant.Add(archive);
        _editSeed = root => root.Entities.Add(new RtEntityTcDto
        {
            RtId = archive.RtId, CkTypeId = ArchiveType, RtWellKnownName = "meters",
            Attributes =
            [
                new RtAttributeTcDto { Id = ArchiveStatus.ToRtCkId(), Value = (int)CkArchiveStatus.Activated },
                new RtAttributeTcDto { Id = ArchiveColumns.ToRtCkId(), Value = new List<object?> { Column("a") } }
            ]
        });

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var columns = (await SingleSnapshot()).Entities.Single().Attributes.Where(a => a.Name == "Columns").ToList();
        Assert.Equal(saved, columns.Count == 1);
        if (saved)
        {
            Assert.Contains("ComputedVersion", columns[0].Before!.Value.GetRawText());
        }
    }

    // ---- secrets inside records --------------------------------------------------------------------------------------

    private void GivenCredentialRecord()
    {
        var record = new CkRecordGraph(Credential, false, false, [], null, [], [],
            new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
            {
                [User] = Attribute(User, AttributeValueTypesDto.String), [Password] = Attribute(Password, AttributeValueTypesDto.Secret)
            }, "test");
        CkRecordGraph? ignored;
        A.CallTo(() => _cache.TryGetRtCkRecord(A<string>._, Credential.ToRtCkId(), out ignored)).Returns(true)
            .AssignsOutAndRefParameters(record);
        A.CallTo(() => _cache.GetRtCkRecord(A<string>._, Credential.ToRtCkId())).Returns(record);
        GivenRuleTypeKnown(new CkTypeAttributeGraph(Login,
            new CkTypeAttributeDto { CkAttributeId = Login, AttributeName = "Login", IsOptional = true },
            new CkAttributeGraph(Login, new CkAttributeDto
            {
                AttributeId = "Login", ValueType = AttributeValueTypesDto.Record, ValueCkRecordId = Credential
            })));
        _editSeed = root => root.Entities[0].Attributes.Add(new RtAttributeTcDto
        {
            Id = Login.ToRtCkId(),
            Value = new RtRecordTcDto
            {
                CkRecordId = Credential.ToRtCkId(), Attributes = [new RtAttributeTcDto { Id = User.ToRtCkId(), Value = "new-user" }]
            }
        });
    }

    private static RtRecord StoredLogin(string user, RtSecretValue password)
    {
        var record = new RtRecord { CkRecordId = Credential.ToRtCkId() };
        record.SetAttributeRawValue("User", user);
        record.SetAttributeRawValue("Password", password);
        return record;
    }

    private static void SetLogin(RtEntity entity, RtRecord login) =>
        entity.SetAttributeValue("Login", AttributeValueTypesDto.Record, login);

    [Fact]
    public async Task ChangedRecord_KeepsItsEncryptedSecret_AndTheWrittenSideHasNone()
    {
        GivenCredentialRecord();
        _seeds[V2.FullName] = [("changed", 1)];
        SetLogin(GivenTenantEntity("changed", 1), StoredLogin("old-user", RtSecretValue.Protected(Envelope)));

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var login = (await SingleSnapshot()).Entities.Single().Attributes.Single(a => a.Name == "Login");
        Assert.Contains(Envelope, login.Before!.Value.GetRawText());
        Assert.Contains("old-user", login.Before.Value.GetRawText());
        Assert.Contains("new-user", login.Written!.Value.GetRawText());
        Assert.DoesNotContain("Password", login.Written.Value.GetRawText());
        Assert.True(login.IsProtected);
        Assert.False(login.IsOmitted);
        Assert.Empty(result.NotRestorable);
        Assert.DoesNotContain(_serviceLog.Lines.Concat(_storeLog.Lines), l => l.Contains(Envelope));
    }

    [Fact]
    public async Task ChangedRecord_PlainTextSecret_IsNotSavedButNamed()
    {
        GivenCredentialRecord();
        _seeds[V2.FullName] = [("changed", 1)];
        SetLogin(GivenTenantEntity("changed", 1), StoredLogin("old-user", RtSecretValue.LegacyPlaintext("hunter2")));

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal("Login", Assert.Single(result.NotRestorable).AttributeName);
        Assert.DoesNotContain(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains("hunter2"));
        Assert.DoesNotContain(result.Warnings.Concat(_serviceLog.Lines).Concat(_storeLog.Lines), l => l.Contains("hunter2"));
    }

    [Fact]
    public async Task RepeatedUpdateAfterAFailure_KeepsTheOriginalRecordWithItsSecret()
    {
        GivenCredentialRecord();
        _seeds[V2.FullName] = [("changed", 1)];
        var entity = GivenTenantEntity("changed", 1);
        SetLogin(entity, StoredLogin("old-user", RtSecretValue.Protected(Envelope)));
        _failImport = true;
        Assert.False((await Update()).Success);
        // What the import wrote before it stopped: the new record with the stored secret carried over.
        SetLogin(entity, StoredLogin("new-user", RtSecretValue.Protected(Envelope)));
        _failImport = false;

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var login = (await Store.GetAsync(TenantId, result.SnapshotId!, Ct))!.Entities.Single().Attributes
            .Single(a => a.Name == "Login");
        Assert.Contains("old-user", login.Before!.Value.GetRawText());
        Assert.Contains(Envelope, login.Before.Value.GetRawText());
    }

    [Fact]
    public async Task RepeatedUpdateAfterAFailure_KeepsTheRecordsOfAListTheSeedEmpties()
    {
        GivenCredentialRecord();
        GivenRuleTypeKnown(new CkTypeAttributeGraph(Login,
            new CkTypeAttributeDto { CkAttributeId = Login, AttributeName = "Login", IsOptional = true },
            new CkAttributeGraph(Login, new CkAttributeDto
            {
                AttributeId = "Login", ValueType = AttributeValueTypesDto.RecordArray, ValueCkRecordId = Credential
            })));
        _editSeed = root => root.Entities[0].Attributes.Add(new RtAttributeTcDto { Id = Login.ToRtCkId(), Value = null });
        _seeds[V2.FullName] = [("changed", 1)];
        var entity = GivenTenantEntity("changed", 1);
        entity.SetAttributeValue("Login", AttributeValueTypesDto.RecordArray,
            new List<RtRecord> { StoredLogin("old-user", RtSecretValue.Protected(Envelope)) });
        Task<BlueprintUpdateResult> Blank() => CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Merge,
            new BlueprintUpdateOptions { Snapshot = BlueprintSnapshotMode.Required, AllowBlanking = true }, Ct);
        _failImport = true;
        Assert.False((await Blank()).Success);
        // The import writes an empty list for a null of the seed.
        entity.SetAttributeValue("Login", AttributeValueTypesDto.RecordArray, new List<RtRecord>());
        _failImport = false;

        var result = await Blank();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var login = (await Store.GetAsync(TenantId, result.SnapshotId!, Ct))!.Entities.Single().Attributes
            .Single(a => a.Name == "Login");
        Assert.Contains("old-user", login.Before!.Value.GetRawText());
    }

    // ---- the second pass ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task AttributeOfTheNewCkModel_IsSavedByTheSecondPass_UnderTheSameId()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        _editSeed = root => root.Entities[0].Attributes.Add(new RtAttributeTcDto { Id = User.ToRtCkId(), Value = "seeded" });
        string? idBefore = null;
        _onCkInstall = () =>
        {
            var header = _backups.Single(b => NameOf(b) == "Shop");
            Assert.DoesNotContain(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains("seeded"));
            idBefore = header.RtId.ToString();
            GivenRuleTypeKnown(Attribute(User, AttributeValueTypesDto.String));
        };

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        Assert.Equal(idBefore, result.SnapshotId);
        Assert.Equal(idBefore, snapshot.Id);
        var added = snapshot.Entities.Single().Attributes.Single(a => a.Name == "User");
        Assert.Equal((false, "seeded"), (added.HadValue, added.Written!.Value.GetString()));
        Assert.Equal(1, snapshot.Entities.Single().Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());
        Assert.Equal("seeded", added.Written.Value.GetString());
        Assert.Equal(5, entity.GetAttributeValueOrDefault<int>("Threshold"));
    }

    private BlueprintMetaRootDto MetaWithoutSeed(BlueprintId id) =>
        new() { BlueprintId = id, CkModelDependencies = _ckDependencies.GetValueOrDefault(id.FullName) };

    /// <summary>A service installs its own version of a CK model, not the lowest one the blueprint accepts.</summary>
    private void GivenServiceInstalls120WithAMigration()
    {
        GivenCkModelUpdate(migratesData: false);
        var model = new CkCompiledModelRoot
        {
            ModelId = new CkModelId("Test-1.2.0"),
            Migrations = new CkCompiledMigrationDataDto
            {
                Meta = new CkMigrationMetaDto { CkModelId = "Test" },
                Scripts =
                [
                    new CkMigrationScriptDto
                    {
                        SourceVersion = "1.1.0", TargetVersion = "1.2.0",
                        Steps = [new CkMigrationStepDto { StepId = "s1", Action = CkMigrationActionType.Update }]
                    }
                ]
            }
        };
        A.CallTo(() => _ckCatalog.GetAsync(new CkModelId("Test-1.2.0"), A<OperationResult>._, A<object?>._,
            A<CancellationToken?>._)).Returns(Task.FromResult<CkCompiledModelRoot?>(model));
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        _onCkInstall = () => GivenInstalledCkModels(("Test", "1.2.0"));
    }

    [Fact]
    public async Task CkModelInstalledInAHigherVersionThanAskedFor_IsJudgedAgainBeforeTheWrite()
    {
        GivenServiceInstalls120WithAMigration();

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var snapshot = await SingleSnapshot();
        Assert.Equal(("1.0.0", "1.2.0"), (snapshot.CkModelsBefore["Test"], snapshot.CkModelsAfter["Test"]));
        Assert.Equal(BlueprintIrreversibleCause.CkMigration, Assert.Single(snapshot.Reversibility.Reasons).Cause);
        Assert.False(result.Reversibility!.IsReversible);
    }

    /// <summary>The first attempt migrated data and stopped before the seed; the second one finds nothing left to migrate.</summary>
    [Fact]
    public async Task RepeatedUpdateAfterAMigrationThatWasNotForeseen_IsNotReversible()
    {
        GivenServiceInstalls120WithAMigration();
        A.CallTo(() => _upgrade.UpgradeModelsAsync(A<string>._, A<IEnumerable<CkModelIdVersionRange>>._,
                A<CkMigrationOptions?>._, A<IReadOnlyDictionary<string, string>?>._, A<CancellationToken>._))
            .Returns(Task.FromResult(new CkModelUpgradeResult { Success = false })).Once()
            .Then.Returns(Task.FromResult(new CkModelUpgradeResult { Success = true }));
        Assert.False((await Update()).Success);
        Assert.DoesNotContain("import", _order);

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Contains(result.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.CkMigration);
        var stored = (await Store.GetAsync(TenantId, result.SnapshotId!, Ct))!;
        Assert.False(stored.Reversibility.IsReversible);
        Assert.Equal("1.0.0", stored.CkModelsBefore["Test"]);
    }

    [Fact]
    public async Task InstallWithoutASeed_ThatMigratesMoreThanForeseen_IsNotReversible()
    {
        GivenServiceInstalls120WithAMigration();
        A.CallTo(() => _catalog.GetAsync(V2, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .ReturnsLazily(() => Task.FromResult(MetaWithoutSeed(V2)));
        A.CallTo(() => _resolver.ResolveAsync(V2, A<CancellationToken>._))
            .Returns(new BlueprintResolutionResult
            {
                RootBlueprintId = V2, Success = true, InstallOrder = [MetaWithoutSeed(V2)], Conflicts = [],
                DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
            });

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V2,
            new BlueprintApplyOptions { Snapshot = BlueprintSnapshotMode.Required }, Ct);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        var snapshot = await SingleSnapshot();
        Assert.Equal("1.2.0", snapshot.CkModelsAfter["Test"]);
        Assert.Contains(snapshot.Reversibility.Reasons, r => r.Cause == BlueprintIrreversibleCause.CkMigration);
    }

    // ---- installs and scripts ------------------------------------------------------------------------------------------

    [Fact]
    public async Task InstallThatChangesADependency_SavesOneBackupPerChangedBlueprint()
    {
        var dep1 = new BlueprintId("Base-1.0.0");
        var dep2 = new BlueprintId("Base-1.1.0");
        _seeds[V1.FullName] = [("changed", 1)];
        _seeds[V2.FullName] = [("changed", 5)];
        _seeds[dep1.FullName] = [("base", 1)];
        _seeds[dep2.FullName] = [("base", 8)];
        GivenTenantEntity("changed", 1);
        GivenTenantEntity("base", 2).SetAttributeValue("RtBlueprintSource", AttributeValueTypesDto.String, dep1.FullName);
        GivenInstalled(dep1);
        A.CallTo(() => _resolver.ResolveAsync(V2, A<CancellationToken>._)).Returns(new BlueprintResolutionResult
        {
            RootBlueprintId = V2, Success = true, InstallOrder = [Meta(dep2), Meta(V2)], Conflicts = [],
            DependencyRanges = new Dictionary<string, List<BlueprintIdVersionRange>>()
        });

        var result = await CreateService().ApplyBlueprintAsync(TenantId, V2,
            new BlueprintApplyOptions { Snapshot = BlueprintSnapshotMode.Required }, Ct);

        Assert.True(result.IsSuccess, string.Join("; ", result.OperationResult.Messages.Select(m => m.MessageText)));
        Assert.Equal(["Base", "Shop"], result.Snapshots.Select(s => s.BlueprintName).Order());
        Assert.Equal(["Base", "Shop"], (await Store.ListAsync(TenantId, null, Ct)).Select(s => s.BlueprintName).Order());
        var header = Assert.Single(await Store.ListAsync(TenantId, "Base", Ct));
        Assert.Equal(("1.0.0", "1.1.0", BlueprintSnapshotState.Completed), (header.FromVersion, header.ToVersion, header.State));
        var saved = (await Store.GetAsync(TenantId, header.Id, Ct))!.Entities.Single();
        Assert.Equal("base", saved.WellKnownName);
        Assert.Equal(2, saved.Attributes.Single(a => a.Name == "Threshold").Before!.Value.GetInt32());
        Assert.DoesNotContain(_backups, b => NameOf(b).EndsWith("#lock", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Preview_ScriptWithoutACatalogModel_IsNotReversible(bool providerKnowsTheScript)
    {
        GivenCkModelUpdate(migratesData: false);
        A.CallTo(() => _ckCatalog.GetAsync(A<CkModelId>._, A<OperationResult>._, A<object?>._, A<CancellationToken?>._))
            .Returns(Task.FromResult<CkCompiledModelRoot?>(null));
        _scripts = A.Fake<ICkMigrationContentProvider>();
        A.CallTo(() => _scripts.HasMigrationsAsync(A<CkModelId>._, A<CancellationToken>._)).Returns(providerKnowsTheScript);
        A.CallTo(() => _scripts.GetMigrationsAsync(A<CkModelId>._, A<CancellationToken>._)).Returns(
        [
            new CkMigrationScriptDto
            {
                SourceVersion = "1.0.0", TargetVersion = "1.1.0",
                Steps = [new CkMigrationStepDto { StepId = "s1", Action = CkMigrationActionType.Update }]
            }
        ]);
        _seeds[V2.FullName] = [("changed", 5)];

        var preview = await Preview(BlueprintUpdateMode.Merge);

        var reason = Assert.Single(preview.Reversibility!.Reasons);
        Assert.Equal(BlueprintIrreversibleCause.CkMigration, reason.Cause);
        Assert.Contains(providerKnowsTheScript ? "1.0.0 -> 1.1.0" : "could not be read", reason.Message);
    }

    // ---- findings of the review ----------------------------------------------------------------------------------------

    /// <summary>AB#11340: saved is the type the entity is stored with, not the one the query named.</summary>
    [Fact]
    public async Task FullUpdate_SavesADeletedDerivedEntityOnceWithItsStoredTypeAndItsAssociations()
    {
        _seeds[V2.FullName] = [("base", 1), ("derived", 2)];
        _editSeed = root => root.Entities.Single(e => e.RtWellKnownName == "derived").CkTypeId = DerivedType;
        GivenTenantEntity("base", 1);
        GivenTenantEntity("derived", 1).CkTypeId = DerivedType;
        GivenTenantEntity("dropped", 3, Personal).CkTypeId = DerivedType;
        var edge = Edge(ParentRole, "dropped", "base");
        edge.OriginCkTypeId = DerivedType;
        _edges.Add(edge);

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Reversibility!.IsReversible);
        Assert.Equal([IdOf("base"), IdOf("derived")], _tenant.Select(e => e.RtId).OrderBy(id => id.Equals(IdOf("derived"))));
        var entities = (await SingleSnapshot()).Entities;
        var changed = Assert.Single(entities, e => e.WellKnownName == "derived");
        Assert.Equal((DerivedType.ToString(), BlueprintSnapshotAction.Changed), (changed.CkTypeId, changed.Action));
        var dropped = Assert.Single(entities, e => e.WellKnownName == "dropped");
        Assert.Equal((DerivedType.ToString(), BlueprintSnapshotAction.Deleted), (dropped.CkTypeId, dropped.Action));
        Assert.Equal(Personal, dropped.Attributes.Single(a => a.Name == "Note").Before!.Value.GetString());
        Assert.Equal(DerivedType.ToString(), Assert.Single(dropped.Associations).OriginCkTypeId);
    }

    /// <summary>The import replaces the document, so the old entity is saved whole and the new one listed as added.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Update_ThatChangesTheTypeOfAnEntity_SavesTheOldEntityWhole(bool toDerived)
    {
        var (oldType, newType) = toDerived ? (RuleType, DerivedType) : (DerivedType, RuleType);
        _seeds[V2.FullName] = [("moved", 2)];
        _editSeed = root => root.Entities.Single().CkTypeId = newType;
        GivenTenantEntity("moved", 1, Personal).CkTypeId = oldType;

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var entities = (await SingleSnapshot()).Entities;
        Assert.Equal(2, entities.Count);
        var old = entities.Single(e => e.Action == BlueprintSnapshotAction.Deleted);
        Assert.Equal((oldType.ToString(), IdOf("moved").ToString()), (old.CkTypeId, old.RtId));
        Assert.Equal(Personal, old.Attributes.Single(a => a.Name == "Note").Before!.Value.GetString());
        var added = entities.Single(e => e.Action == BlueprintSnapshotAction.Added);
        Assert.Equal((newType.ToString(), IdOf("moved").ToString()), (added.CkTypeId, added.RtId));
    }

    /// <summary>The associations move to the new type before the import, so it replaces the to-one association to "a".</summary>
    [Fact]
    public async Task Update_ThatChangesTypeAndParent_SavesTheOldParentAsReplaced()
    {
        _seeds[V2.FullName] = [("moved", 1), ("a", 1), ("b", 1)];
        _editSeed = root =>
        {
            var moved = root.Entities.Single(e => e.RtWellKnownName == "moved");
            moved.CkTypeId = DerivedType;
            moved.Associations = [SeedEdge(ParentRole, "b"), SeedEdge(RelatedRole, "a")];
        };
        foreach (var key in new[] { "moved", "a", "b" })
        {
            GivenTenantEntity(key, 1);
        }

        _edges.Add(Edge(ParentRole, "moved", "a"));
        _edges.Add(Edge(RelatedRole, "moved", "a"));

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var entities = (await SingleSnapshot()).Entities;
        string parent = ParentRole.ToRtCkId().ToString(), related = RelatedRole.ToRtCkId().ToString();
        Assert.Equal(new[] { (parent, IdOf("a").ToString(), true, false), (related, IdOf("a").ToString(), true, true) }.Order(),
            entities.Single(e => e.Action == BlueprintSnapshotAction.Deleted).Associations
                .Select(a => (a.RoleId, a.TargetRtId, a.ExistedBefore, a.ExistsAfter)).Order());
        var added = Assert.Single(entities.Single(e => e.Action == BlueprintSnapshotAction.Added).Associations);
        Assert.Equal((parent, IdOf("b").ToString(), false, true),
            (added.RoleId, added.TargetRtId, added.ExistedBefore, added.ExistsAfter));
    }

    [Fact]
    public async Task OneRtIdUnderTwoTypes_BothEntitiesAreSaved()
    {
        _seeds[V2.FullName] = [("same", 5), ("same", 6)];
        _editSeed = root => root.Entities[1].CkTypeId = OtherType;
        GivenTenantEntity("same", 1);
        _tenant.Add(new RtEntity(OtherType, IdOf("same"), new Dictionary<string, object?>
        {
            ["RtBlueprintSource"] = V1.FullName, ["RtBlueprintLocked"] = true, ["Threshold"] = 2, ["Note"] = "same"
        }) { RtWellKnownName = "same" });

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Equal([(OtherType.ToString(), 2, 6), (RuleType.ToString(), 1, 5)], (await SingleSnapshot()).Entities.Select(e =>
        {
            var threshold = e.Attributes.Single(a => a.Name == "Threshold");
            return (e.CkTypeId, threshold.Before!.Value.GetInt32(), threshold.Written!.Value.GetInt32());
        }).Order());
    }

    [Theory]
    [InlineData(BlueprintSnapshotMode.AllowWithout)]
    [InlineData(BlueprintSnapshotMode.Required)]
    public async Task MigrationModeWithoutAHistoryEntry_NeverOverwritesSilentlyWithoutABackup(BlueprintSnapshotMode mode)
    {
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        A.CallTo(() => _history.GetCurrentByBlueprintNameAsync(TenantId, "Shop", A<CancellationToken>._))
            .Returns(Task.FromResult<TenantBlueprintInfo?>(null));

        var result = await CreateService().ApplyUpdateAsync(TenantId, V2, BlueprintUpdateMode.Migration,
            new BlueprintUpdateOptions { Snapshot = mode, ContinueOnError = true }, Ct);

        Assert.Contains(result.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        if (mode == BlueprintSnapshotMode.Required)
        {
            Assert.False(result.Success);
            Assert.Equal(BlueprintSnapshotErrorCodes.Failed, result.SnapshotErrorCode);
            Assert.Equal(1, entity.GetAttributeValueOrDefault<int>("Threshold"));
            return;
        }

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Contains(result.Warnings, w => w.StartsWith("No backup, no way back", StringComparison.Ordinal));
        Assert.Contains(_serviceLog.Lines, l => l.StartsWith("No backup, no way back", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BlueprintInstalledAsADependency_IsSavedWithItsInstalledVersion()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);
        A.CallTo(() => _history.GetCurrentByBlueprintNameAsync(TenantId, "Shop", A<CancellationToken>._))
            .Returns(Task.FromResult<TenantBlueprintInfo?>(null));

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.True(result.Reversibility!.IsReversible, string.Join("; ", result.Reversibility.Reasons.Select(r => r.Message)));
        Assert.Equal("1.0.0", (await SingleSnapshot()).FromVersion);
    }

    [Fact]
    public async Task LockRefusedByTheDatabase_IsLookedAtAgain()
    {
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1);

        // The winner becomes visible only after the write of the loser was refused.
        _onNextInsert = () => throw new InvalidOperationException("write conflict");
        var token = await Store.TryLockAsync(TenantId, "Shop", Ct);
        Assert.NotNull(token);
        await Store.ReleaseLockAsync(TenantId, "Shop", token, Ct);

        _onNextInsert = () =>
        {
            _onNextInsert = () =>
            {
                var winner = new RtEntity(BackupType, OctoObjectId.GenerateNewId(), new Dictionary<string, object?>
                {
                    ["BlueprintName"] = "Shop#lock", ["SnapshotJson"] = string.Empty
                });
                _backups.Add(winner);
                SetLock("winner", DateTime.UtcNow.AddMinutes(5));
                throw new InvalidOperationException("write conflict");
            };
            throw new InvalidOperationException("write conflict");
        };
        var result = await Update(snapshot: BlueprintSnapshotMode.AllowWithout);

        Assert.False(result.Success);
        Assert.Equal(BlueprintSnapshotErrorCodes.Running, result.SnapshotErrorCode);
        Assert.Empty(_order);
    }

    [Fact]
    public async Task AttributeThatBecomesASecret_LeavesNoPlainTextInTheBackup()
    {
        GivenCkModelUpdate(migratesData: true);
        _seeds[V2.FullName] = [("changed", 5)];
        GivenTenantEntity("changed", 1, Personal);
        GivenTenantEntity("orphan", 3, Personal);
        _onCkInstall = () => GivenRuleTypeKnown(Attribute(Note, AttributeValueTypesDto.Secret));

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains(Personal));
        Assert.Equal(["changed", "orphan"], result.NotRestorable.Select(n => n.EntityWellKnownName).Order());
        Assert.All((await SingleSnapshot()).Entities, e => Assert.True(e.Attributes.Single(a => a.Name == "Note").IsProtected));
    }

    [Fact]
    public async Task RecordMemberThatBecomesASecret_LeavesNoPlainTextInTheBackup()
    {
        GivenCredentialRecord();
        GivenCkModelUpdate(migratesData: true);
        _seeds[V2.FullName] = [("changed", 5)];
        SetLogin(GivenTenantEntity("changed", 1), StoredLogin(Personal, RtSecretValue.Protected(Envelope)));
        _onCkInstall = () =>
        {
            var record = new CkRecordGraph(Credential, false, false, [], null, [], [],
                new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
                {
                    [User] = Attribute(User, AttributeValueTypesDto.Secret), [Password] = Attribute(Password, AttributeValueTypesDto.Secret)
                }, "test");
            CkRecordGraph? ignored;
            A.CallTo(() => _cache.TryGetRtCkRecord(A<string>._, Credential.ToRtCkId(), out ignored)).Returns(true)
                .AssignsOutAndRefParameters(record);
        };

        var result = await Update();

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(_backups, b => b.GetAttributeStringValueOrDefault("SnapshotJson")!.Contains(Personal));
        Assert.Equal("Login", Assert.Single(result.NotRestorable).AttributeName);
    }

    [Fact]
    public async Task FileOfADeletedEntity_IsNamedAsNotRestorable()
    {
        var file = new CkId<CkAttributeId>("Test-1.0.0/File");
        GivenRuleTypeKnown(Attribute(file, AttributeValueTypesDto.BinaryLinked));
        _seeds[V2.FullName] = [("kept", 1)];
        GivenTenantEntity("kept", 1);
        GivenTenantEntity("orphan", 3).SetAttributeRawValue("File", "file-reference");

        var result = await Update(BlueprintUpdateMode.Full);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        var named = Assert.Single(result.NotRestorable);
        Assert.Equal(("orphan", "File"), (named.EntityWellKnownName, named.AttributeName));
    }

    [Fact]
    public async Task IncompleteBackupThatCannotBeReplaced_DoesNotStopTheUpdate_AndIsNamed()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        _onCkInstall = () =>
        {
            entity.SetAttributeValue("Threshold", AttributeValueTypesDto.Integer, 3);
            _failInsert = true;
        };

        var result = await Update(snapshot: BlueprintSnapshotMode.AllowWithout);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Contains(result.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        Assert.Contains(result.Warnings, w => w.Contains("do not use it"));
    }

    [Fact]
    public async Task IncompleteBackupOfAFailedUpdate_IsReplacedAtTheEnd_AndTheNextUpdateSaysSo()
    {
        GivenCkModelUpdate(migratesData: false);
        _seeds[V2.FullName] = [("changed", 5)];
        var entity = GivenTenantEntity("changed", 1);
        _onCkInstall = () =>
        {
            entity.SetAttributeValue("Threshold", AttributeValueTypesDto.Integer, 3);
            _failInsert = true;
        };
        _onImport = () =>
        {
            _failInsert = false;
            return Task.CompletedTask;
        };
        _failImport = true;

        Assert.False((await Update(snapshot: BlueprintSnapshotMode.AllowWithout)).Success);

        var left = await SingleSnapshot();
        Assert.Empty(left.Entities);
        Assert.Contains(left.Reversibility.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);

        _failImport = false;
        _onCkInstall = () => { };
        var result = await Update(snapshot: BlueprintSnapshotMode.AllowWithout);

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.Contains(result.Reversibility!.Reasons, r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
    }
}
