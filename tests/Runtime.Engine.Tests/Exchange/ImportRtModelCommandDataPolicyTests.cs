using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Logging;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.TypeWriteAccessTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     A user-initiated RT import that carries the caller's roles applies the caller's
///     data-permission write rules (the import runs on a system session, so the repository funnel never sees the caller):
///     a type without a Write grant and a stored record of another owner under an owned-only grant are refused (4973), an
///     owner value that is not the caller is refused (10106); nothing is written or committed. Without roles (producers
///     that do not pass them yet) the import is unchanged and logs a warning per protected type; the system path is never checked.
/// </summary>
public class ImportRtModelCommandDataPolicyTests : IDisposable
{
    private const string Tenant = "tenant1";
    private const string Caller = "caller";
    private const string OtherUser = "someone-else";
    private const string OwnedRole = "NoteOwner";
    private const string OwnedNoteType = "Test/OwnedNote";
    private const string CreatorNoteType = "Test/CreatorNote";
    private const string ClosedType = "Test/Closed";
    private const string OpenNoteType = "Test/OpenNote";
    private const string ForeignNoteType = "Test/ForeignNote";
    private readonly List<string> _tempFiles = [];

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            File.Delete(file);
        }
    }

    private string TempFile()
    {
        var path = Path.GetTempFileName();
        _tempFiles.Add(path);
        return path;
    }

    private static RtDataPolicyTable Policies() =>
        new(
        [
            new RtDataPolicyRule("owned", new HashSet<string> { OwnedNoteType, CreatorNoteType },
                [RtDataAction.Read, RtDataAction.Write], true, false, new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("closed", new HashSet<string> { ClosedType },
                [RtDataAction.Read, RtDataAction.Write], false, false, new HashSet<string> { "Admin" })
        ]);

    private sealed class Harness
    {
        public Harness()
        {
            A.CallTo(() => Repository.TenantId).Returns(Tenant);
            A.CallTo(() => Repository.GetSessionAsync()).Returns(Task.FromResult(Session));
            A.CallTo(() => Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._))
                .Returns(Task.FromResult(Policies()));
            A.CallTo(() => CkCache.IsTenantLoaded(Tenant)).Returns(true);
            A.CallTo(() => CkCache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
                .Returns(new List<CkModelIdVersionRange>());
            var graphs = new[]
            {
                OwnedGraph(OwnedNoteType, "Name"), OwnedGraph(CreatorNoteType, null), OwnedGraph(ClosedType, null),
                OwnedGraph(OpenNoteType, null), OwnedGraph(ForeignNoteType, "Name")
            };
            foreach (var graph in graphs)
            {
                var rtId = graph.CkTypeId.ToRtCkId();
                var graphOut = (CkTypeGraph?)graph;
                A.CallTo(() => CkCache.GetRtCkType(Tenant, rtId)).Returns(graph);
                A.CallTo(() => CkCache.TryGetRtCkType(Tenant, rtId, out graphOut)).Returns(true)
                    .AssignsOutAndRefParameters(graph);
                A.CallTo(() => CkCache.TryGetCkType(Tenant, graph.CkTypeId, out graphOut)).Returns(true)
                    .AssignsOutAndRefParameters(graph);
            }

            A.CallTo(() => CkCache.GetCkTypes(Tenant)).Returns(graphs);
            A.CallTo(() => Repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
                .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                    OctoObjectId.GenerateNewId())));
            A.CallTo(() => Repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
                .ReturnsLazily(call =>
                {
                    var ids = call.GetArgument<IReadOnlyList<OctoObjectId>>(2)!;
                    var type = call.GetArgument<RtCkId<CkTypeId>>(1)!;
                    var items = Stored.Where(e => ids.Contains(e.RtId) && e.RtState != RtState.Archived &&
                                                  e.CkTypeId!.SemanticVersionedFullName == type.SemanticVersionedFullName)
                        .ToList();
                    return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(items, items.Count, null,
                        null));
                });
            // The raw read by id: within the collection root, whatever the stored type and state (as the persistence
            // reads a document by id), unlike the type- and state-filtered query above.
            A.CallTo(() => Repository.GetRtEntityByRtIdAsync(A<IOctoSession>._, A<RtEntityId>._))
                .ReturnsLazily(call =>
                {
                    var id = call.GetArgument<RtEntityId>(1)!;
                    return Task.FromResult(Stored.FirstOrDefault(e => e.RtId == id.RtId));
                });
            A.CallTo(() => Repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
                    A<BulkOperationOptions>._))
                .Invokes(call => Written.AddRange(call.GetArgument<IEnumerable<RtEntity>>(1)!));
        }

        public IRuntimeRepository Repository { get; } = A.Fake<IRuntimeRepository>();
        public ICkCacheService CkCache { get; } = A.Fake<ICkCacheService>();
        public IDataPermissionResolver Resolver { get; } = A.Fake<IDataPermissionResolver>();
        public IRtYamlSerializer Yaml { get; } = A.Fake<IRtYamlSerializer>();
        public IRtJsonSerializer Json { get; } = A.Fake<IRtJsonSerializer>();
        public IOctoSession Session { get; } = A.Fake<IOctoSession>();
        public CapturingLogger Logger { get; } = new();
        public List<RtEntity> Stored { get; } = [];
        public List<RtEntity> Written { get; } = [];

        public ImportRtModelCommand CreateCommand() =>
            new(Logger, CkCache, Yaml, Json, A.Fake<IRtImportAuditTrail>(), new RtImportOptions(), Resolver,
                A.Fake<IAuditEventSink>());

        public void YamlReturns(params RtEntityTcDto[] entities)
        {
            var root = new RtModelRootTcDto { Entities = entities.ToList() };
            A.CallTo(() => Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
                .Returns(Task.FromResult(root));
        }

        public void JsonReturnsBulks(params RtEntityTcDto[][] bulks)
        {
            A.CallTo(() => Json.DeserializeStreamAsync(A<Stream>._, A<CancellationToken?>._))
                .ReturnsLazily(() => Task.FromResult<IRtDeserializeStream>(new FakeRtDeserializeStream(bulks)));
        }

        public void StoreOwnedNote(OctoObjectId rtId, string owner, string type = OwnedNoteType,
            RtState state = RtState.Active)
        {
            var entity = new RtEntity(Rt(type), rtId) { RtCreatedBy = owner, RtState = state };
            entity.SetAttributeRawValue("Name", owner);
            Stored.Add(entity);
        }

        public int Warnings(string containing) =>
            Logger.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains(containing));

        public void NothingMayBeCommitted()
        {
            Assert.Empty(Written);
            A.CallTo(() => Session.CommitTransactionAsync()).MustNotHaveHappened();
        }
    }

    private sealed class CapturingLogger : ILogger<ImportRtModelCommand>
    {
        private readonly object _lock = new();
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (_lock)
                {
                    return _entries.ToList();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_lock)
            {
                _entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }

    private static CkTypeGraph OwnedGraph(string rtId, string? ownerAttributePath)
    {
        var name = NameAttr();
        return new CkTypeGraph(new CkId<CkTypeId>(rtId.Replace("Test/", $"{Model}/")), isAbstract: false,
            isFinal: false, isCollectionRoot: false, baseTypes: [], derivedFromCkTypeId: null,
            definingCollectionRootCkTypeId: null, derivedTypes: [], definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false, ownerAttributePath: ownerAttributePath);
    }

    private static RtEntityTcDto Dto(string ckType, string? name, OctoObjectId? rtId = null, string? createdBy = null)
    {
        var dto = new RtEntityTcDto
        {
            RtId = rtId ?? OctoObjectId.GenerateNewId(), CkTypeId = Rt(ckType), RtCreatedBy = createdBy
        };
        if (name != null)
        {
            dto.Attributes.Add(new RtAttributeTcDto
            {
                Id = new CkId<CkAttributeId>($"{Model}/Name").ToRtCkId(), Value = name
            });
        }

        return dto;
    }

    private static RtImportCallerContext WithRoles(params string[] roles) =>
        RtImportCallerContext.UserInitiated(Caller, RtPrincipalKind.Interactive, roles);

    private static RtImportCallerContext WithoutRoles() =>
        RtImportCallerContext.UserInitiated(Caller, RtPrincipalKind.Interactive);

    [Fact]
    public async Task OwnedOnlyCaller_ImportsRecordWithForeignOwner_IsRefusedWith10106_AndCommitsNothing()
    {
        var h = new Harness();
        h.YamlReturns(Dto(OwnedNoteType, Caller), Dto(OwnedNoteType, OtherUser));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert, WithRoles(OwnedRole)));

        Assert.Equal(DataPermissionRules.OwnerValueMessageNumber, ex.MessageNumber);
        Assert.Single(ex.Messages);
        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_UpsertOverForeignRecord_RewritingTheOwnerToSelf_IsRefusedWith4973()
    {
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser);
        h.YamlReturns(Dto(OwnedNoteType, Caller, foreignId));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Theory]
    [InlineData(ImportStrategy.Upsert)]
    [InlineData(ImportStrategy.Insert)]
    public async Task OwnedOnlyCaller_OverwritingAnArchivedForeignRecord_IsRefusedWith4973(ImportStrategy strategy)
    {
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser, state: RtState.Archived);
        h.YamlReturns(Dto(OwnedNoteType, Caller, foreignId));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, strategy, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Theory]
    [InlineData(OwnedNoteType)]
    [InlineData(OpenNoteType)]
    public async Task Caller_OverwritingARecordStoredAsAnotherType_IsRefusedWith4973(string importedType)
    {
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser, ForeignNoteType);
        h.YamlReturns(Dto(importedType, Caller, foreignId));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task CallerWithoutWriteGrant_ImportIntoProtectedType_IsRefusedWith4973()
    {
        var h = new Harness();
        h.YamlReturns(Dto(ClosedType, "x"));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_ImportsOwnRecords_IsWritten()
    {
        var h = new Harness();
        var ownId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(ownId, Caller);
        h.YamlReturns(Dto(OwnedNoteType, Caller), Dto(OwnedNoteType, Caller, ownId));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        Assert.Equal(2, h.Written.Count);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task OwnedOnlyCaller_TypeWithoutOwnerAttribute_ForeignCreatorRefused_MissingCreatorStamped()
    {
        var refused = new Harness();
        refused.YamlReturns(Dto(CreatorNoteType, "x", createdBy: OtherUser));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => refused.CreateCommand().ImportAsCallerAsync(
            refused.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert,
            WithRoles(OwnedRole)));
        Assert.Equal(DataPermissionRules.OwnerValueMessageNumber, ex.MessageNumber);
        refused.NothingMayBeCommitted();

        var stamped = new Harness();
        stamped.YamlReturns(Dto(CreatorNoteType, "x"));
        await stamped.CreateCommand().ImportAsCallerAsync(stamped.Repository, TempFile(),
            ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert, WithRoles(OwnedRole));
        Assert.Equal(Caller, Assert.Single(stamped.Written).RtCreatedBy);
    }

    [Fact]
    public async Task OwnedOnlyCaller_Json_OffenderInALaterBulk_CommitsNothing()
    {
        var h = new Harness();
        h.JsonReturnsBulks([Dto(OwnedNoteType, Caller)], [Dto(OwnedNoteType, OtherUser)]);

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), "application/json", ImportStrategy.Insert, WithRoles(OwnedRole)));

        Assert.Equal(DataPermissionRules.OwnerValueMessageNumber, ex.MessageNumber);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task CallerContextWithoutRoles_IsUnchanged_AndWarnsOncePerProtectedType()
    {
        var h = new Harness();
        h.YamlReturns(Dto(OwnedNoteType, OtherUser), Dto(OwnedNoteType, OtherUser), Dto(ClosedType, "x"));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Insert, WithoutRoles());

        Assert.Equal(3, h.Written.Count);
        Assert.Equal(1, h.Warnings(OwnedNoteType));
        Assert.Equal(1, h.Warnings(ClosedType));
        Assert.True(h.Warnings(Caller) >= 2);
    }

    [Fact]
    public async Task SystemImport_IsNeverChecked()
    {
        var h = new Harness();
        h.YamlReturns(Dto(OwnedNoteType, OtherUser), Dto(ClosedType, "x"));

        await h.CreateCommand().ImportAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Insert);

        Assert.Equal(2, h.Written.Count);
        A.CallTo(() => h.Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).MustNotHaveHappened();
    }
}
