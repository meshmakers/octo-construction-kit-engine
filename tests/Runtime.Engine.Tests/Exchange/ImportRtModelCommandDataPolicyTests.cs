using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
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
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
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
///     or a queue message that do not pass them) the caller is judged as a caller without roles (fail closed, AB#10108) and a warning
///     per protected type is logged; the system path is never checked.
/// </summary>
public class ImportRtModelCommandDataPolicyTests : IDisposable
{
    private const string Tenant = "tenant1";
    private const string Caller = "caller";
    private const string OtherUser = "someone-else";
    private const string OwnedRole = "NoteOwner";
    private const string OwnedNoteType = "Test/OwnedNote";
    private const string SharedNoteType = "Test/SharedNote"; // Owner set (StringArray "Owners")
    private const string CreatorNoteType = "Test/CreatorNote";
    private const string ClosedType = "Test/Closed";
    private const string OpenNoteType = "Test/OpenNote";
    private const string ForeignNoteType = "Test/ForeignNote";

    // AB#10108: collection roots with derived types.
    private const string DocType = "Test/Doc"; // root, no policy; derived SubDoc, no policy
    private const string SubDocType = "Test/SubDoc";
    private const string OwnedBaseType = "Test/OwnedBase"; // root, owned-only; derived OwnedSub (inherits the policy)
    private const string OwnedSubType = "Test/OwnedSub";
    private const string PlainBaseType = "Test/PlainBase"; // root, no policy; derived LockedSub is Admin-only
    private const string LockedSubType = "Test/LockedSub";
    private static readonly RtCkId<CkAssociationRoleId> RelatedRole = new("Test/Related");

    // To-one outbound role (ZeroOrOne) of OwnedNote and Closed: an Upsert that points it at another target replaces
    // (deletes) the stored edge, AB#5296.
    private static readonly RtCkId<CkAssociationRoleId> PointsToRole = new("Test/PointsTo");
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
            new RtDataPolicyRule("owned", new HashSet<string> { OwnedNoteType, CreatorNoteType, OwnedBaseType, SharedNoteType },
                [RtDataAction.Read, RtDataAction.Write], true, false, new HashSet<string> { OwnedRole }),
            new RtDataPolicyRule("closed", new HashSet<string> { ClosedType, LockedSubType },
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
                OwnedGraph(OwnedNoteType, "Name", PointsToOut(OwnedNoteType)), OwnedGraph(CreatorNoteType, null),
                OwnedGraph(ClosedType, null, PointsToOut(ClosedType)),
                OwnedGraph(OpenNoteType, null), OwnedGraph(ForeignNoteType, "Name"),
                RootGraph(DocType, SubDocType), SubGraph(SubDocType, DocType),
                RootGraph(OwnedBaseType, OwnedSubType), SubGraph(OwnedSubType, OwnedBaseType),
                RootGraph(PlainBaseType, LockedSubType), SubGraph(LockedSubType, PlainBaseType),
                SharedGraph()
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
                                                  e.CkTypeId != null &&
                                                  e.CkTypeId.SemanticVersionedFullName == type.SemanticVersionedFullName)
                        .ToList();
                    return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(items, items.Count, null,
                        null));
                });
            // The raw read by id: within the collection root, whatever the stored type and state (as the persistence
            // reads a document by id), unlike the type- and state-filtered query above.
            A.CallTo(() => Repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyCollection<OctoObjectId>>._))
                .ReturnsLazily(call =>
                {
                    var ids = call.GetArgument<IReadOnlyCollection<OctoObjectId>>(2)!;
                    return Task.FromResult<IReadOnlyList<RtEntity>>(Stored.Where(e => ids.Contains(e.RtId)).ToList());
                });
            A.CallTo(() => CkCache.GetRtCkAssociationRole(Tenant, RelatedRole)).Returns(new CkAssociationRoleGraph(
                new CkId<CkAssociationRoleId>($"{Model}/Related"), "relatedFrom", "related", MultiplicitiesDto.N,
                MultiplicitiesDto.N, [], new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), "test"));
            A.CallTo(() => CkCache.GetRtCkAssociationRole(Tenant, PointsToRole)).Returns(new CkAssociationRoleGraph(
                new CkId<CkAssociationRoleId>($"{Model}/PointsTo"), "pointedFrom", "pointsTo", MultiplicitiesDto.N,
                MultiplicitiesDto.ZeroOrOne, [], new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), "test"));
            A.CallTo(() => Repository.BulkRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtAssociation>>._,
                    A<BulkOperationOptions>._))
                .Invokes(call => WrittenEdges.AddRange(call.GetArgument<IEnumerable<RtAssociation>>(1)!));
            // The tenant's current outbound edges per origin (read by the to-one replacement, AB#5296).
            A.CallTo(() => Repository.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtEntityId>>._,
                    A<RtAssociationExtendedQueryOptions>._))
                .ReturnsLazily(call =>
                {
                    var origins = call.GetArgument<IEnumerable<RtEntityId>>(1)!.ToList();
                    var byOrigin = origins.ToDictionary(o => o, o =>
                    {
                        var items = StoredEdges.Where(e => e.OriginRtId == o.RtId).ToList();
                        return new ResultSet<RtAssociation>(items, items.Count, null, null);
                    });
                    return Task.FromResult<IMultipleOriginResultSet<RtAssociation>>(
                        new AssociationMultipleOriginResultSet(byOrigin));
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
        public List<RtAssociation> WrittenEdges { get; } = [];
        public List<RtAssociation> StoredEdges { get; } = [];

        public RtAssociation StorePointsToEdge(OctoObjectId originRtId, string originType, OctoObjectId targetRtId,
            string targetType)
        {
            var edge = new RtAssociation
            {
                AssociationId = OctoObjectId.GenerateNewId(), AssociationRoleId = PointsToRole,
                OriginRtId = originRtId, OriginCkTypeId = Rt(originType), TargetRtId = targetRtId,
                TargetCkTypeId = Rt(targetType)
            };
            StoredEdges.Add(edge);
            return edge;
        }

        public void NoEdgeMayBeWrittenOrDeleted()
        {
            Assert.Empty(WrittenEdges);
            A.CallTo(() => Repository.DeleteRtAssociationsByIdAsync(A<IOctoSession>._,
                A<IEnumerable<OctoObjectId>>._)).MustNotHaveHappened();
        }

        public void NoStoredRecordWasRead() =>
            A.CallTo(() => Repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyCollection<OctoObjectId>>._)).MustNotHaveHappened();

        public IAuditEventSink AuditSink { get; } = A.Fake<IAuditEventSink>();

        public ImportRtModelCommand CreateCommand() =>
            new(Logger, CkCache, Yaml, Json, A.Fake<IRtImportAuditTrail>(), new RtImportOptions(), Resolver,
                AuditSink);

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

        public void StoreSharedNote(OctoObjectId rtId, params string[] owners)
        {
            var entity = new RtEntity(Rt(SharedNoteType), rtId) { RtCreatedBy = OtherUser };
            entity.SetAttributeRawValue("Owners", owners.ToList());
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

    private static CkGraphDirectedAssociations PointsToOut(string originRtId) =>
        new([], new CkGraphAssociationInheritance(),
            new CkGraphAssociationInheritance(
            [
                new CkTypeAssociationGraph("pointsTo", MultiplicitiesDto.ZeroOrOne,
                    new CkId<CkAssociationRoleId>($"{Model}/PointsTo"), CkOf(originRtId), CkOf(OpenNoteType), null)
            ], []));

    private static CkTypeGraph OwnedGraph(string rtId, string? ownerAttributePath,
        CkGraphDirectedAssociations? associations = null)
    {
        var name = NameAttr();
        return new CkTypeGraph(new CkId<CkTypeId>(rtId.Replace("Test/", $"{Model}/")), isAbstract: false,
            isFinal: false, isCollectionRoot: false, baseTypes: [], derivedFromCkTypeId: null,
            definingCollectionRootCkTypeId: null, derivedTypes: [], definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
            indexes: [], associations: associations ?? new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false, ownerAttributePath: ownerAttributePath);
    }

    private static CkTypeGraph SharedGraph()
    {
        var name = NameAttr();
        var ownersId = new CkId<CkAttributeId>($"{Model}/Owners");
        var owners = new CkTypeAttributeGraph(ownersId,
            new CkTypeAttributeDto { CkAttributeId = ownersId, AttributeName = "Owners", IsOptional = true },
            new CkAttributeGraph(ownersId,
                new CkAttributeDto { AttributeId = "Owners", ValueType = AttributeValueTypesDto.StringArray }));
        return new CkTypeGraph(CkOf(SharedNoteType), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null, derivedTypes: [],
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>
            {
                [name.CkAttributeId] = name, [owners.CkAttributeId] = owners
            },
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false, ownerAttributePath: "Owners");
    }

    private static RtEntityTcDto SharedDto(OctoObjectId? rtId, params string[] owners)
    {
        var dto = new RtEntityTcDto { RtId = rtId ?? OctoObjectId.GenerateNewId(), CkTypeId = Rt(SharedNoteType) };
        dto.Attributes.Add(new RtAttributeTcDto
        {
            Id = new CkId<CkAttributeId>($"{Model}/Owners").ToRtCkId(), Value = owners.ToList()
        });
        return dto;
    }

    // ---- Owner sets (StringArray owner attribute) through the caller import ----

    [Fact]
    public async Task OwnedOnlyCaller_ImportsNewRecordListingAnotherOwner_IsRefusedWith10106()
    {
        var h = new Harness();
        h.YamlReturns(SharedDto(null, Caller, OtherUser));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert, WithRoles(OwnedRole)));

        Assert.Equal(DataPermissionRules.OwnerValueMessageNumber, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_UpsertOfACoOwnedRecord_DroppingTheCoOwner_IsRefusedWith10106()
    {
        var h = new Harness();
        var sharedId = OctoObjectId.GenerateNewId();
        h.StoreSharedNote(sharedId, Caller, OtherUser);
        h.YamlReturns(SharedDto(sharedId, Caller));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(DataPermissionRules.OwnerValueMessageNumber, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_UpsertOfACoOwnedRecord_KeepingTheOwnerSet_IsWritten()
    {
        var h = new Harness();
        var sharedId = OctoObjectId.GenerateNewId();
        h.StoreSharedNote(sharedId, Caller, OtherUser);
        h.YamlReturns(SharedDto(sharedId, OtherUser, Caller), SharedDto(null, Caller));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        Assert.Equal(2, h.Written.Count);
    }

    [Fact]
    public async Task OwnedOnlyCaller_UpsertOfARecordOwnedByOthersOnly_IsRefusedWith4973()
    {
        var h = new Harness();
        var sharedId = OctoObjectId.GenerateNewId();
        h.StoreSharedNote(sharedId, OtherUser);
        h.YamlReturns(SharedDto(sharedId, OtherUser));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
    }

    private static CkId<CkTypeId> CkOf(string rtId) => new(rtId.Replace("Test/", $"{Model}/"));

    private static CkTypeGraph RootGraph(string rtId, params string[] derivedRtIds)
    {
        var name = NameAttr();
        return new CkTypeGraph(CkOf(rtId), isAbstract: false, isFinal: false, isCollectionRoot: true, baseTypes: [],
            derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null,
            derivedTypes: derivedRtIds.Select(d => new CkGraphTypeInheritance(CkOf(d), CkOf(rtId), 0)).ToList(),
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false, ownerAttributePath: "Name");
    }

    private static CkTypeGraph SubGraph(string rtId, string baseRtId)
    {
        var name = NameAttr();
        return new CkTypeGraph(CkOf(rtId), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [new CkGraphTypeInheritance(CkOf(rtId), CkOf(baseRtId), 0)],
            derivedFromCkTypeId: CkOf(baseRtId), definingCollectionRootCkTypeId: CkOf(baseRtId), derivedTypes: [],
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false, ownerAttributePath: "Name");
    }

    private static RtEntityTcDto WithEdge(RtEntityTcDto dto, OctoObjectId targetRtId, string targetType,
        RtCkId<CkAssociationRoleId>? role = null)
    {
        dto.Associations =
        [
            new RtAssociationTcDto
            {
                RoleId = role ?? RelatedRole, TargetRtId = targetRtId, TargetCkTypeId = Rt(targetType)
            }
        ];
        return dto;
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
    public async Task AuditOnlyPolicy_ClientCredentialsCaller_WriteViolationNamesTheClient_NeverTheSubject()
    {
        // The import's write-violation event (log form and counter tag) names the caller's client id, never the
        // subject; without the client id on the security context it fell back to 'none'.
        var h = new Harness();
        A.CallTo(() => h.Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).Returns(Task.FromResult(
            new RtDataPolicyTable(
            [
                new RtDataPolicyRule("closed-audit", new HashSet<string> { ClosedType }, [RtDataAction.Write], false,
                    true, new HashSet<string> { "Admin" })
            ])));
        h.YamlReturns(Dto(ClosedType, Caller));
        var service = RtImportCallerContext.UserInitiated("svc-subject-0815", RtPrincipalKind.Client, ["Reader"])
            .WithClientId("pipeline-sa");

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Insert, service);

        A.CallTo(() => h.AuditSink.PublishAsync(A<AuditEvent>.That.Matches(e =>
            e.Category == "DataPermissions.WriteViolation" &&
            LoggingAuditEventSink.LoggableMessage(e).StartsWith("Client 'pipeline-sa' ") &&
            !LoggingAuditEventSink.LoggableMessage(e).Contains("svc-subject-0815")))).MustHaveHappenedOnceExactly();
    }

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
    public async Task Caller_OverwritingARecordStoredAsAnotherType_IsRefusedLikeAMissingEntity(string importedType)
    {
        // AB#10489: the stored-type step refuses it before the data-policy check (4973). The types of this harness have
        // no resolvable collection root, so they count as sharing their collection and the record is read (fail closed).
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser, ForeignNoteType);
        h.YamlReturns(Dto(importedType, Caller, foreignId));

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() => h.CreateCommand().ImportAsCallerAsync(
            h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Contains(foreignId.ToString(), ex.Message);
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
    public async Task CallerContextWithoutRoles_IntoProtectedTypes_IsRefused_FailClosed_AndWarnsOncePerProtectedType()
    {
        // AB#10108 abuse case 4: a producer or queue message without roles is judged as a caller without roles.
        var h = new Harness();
        h.YamlReturns(Dto(OwnedNoteType, Caller), Dto(OwnedNoteType, Caller), Dto(ClosedType, "x"));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Insert, WithoutRoles()));

        Assert.Equal(4973, ex.MessageNumber);
        Assert.Equal(3, ex.Messages.Count);
        h.NothingMayBeCommitted();
        Assert.Equal(1, h.Warnings(OwnedNoteType));
        Assert.Equal(1, h.Warnings(ClosedType));
        Assert.True(h.Warnings("fail closed") >= 2);
    }

    [Fact]
    public async Task CallerContextWithoutRoles_IntoTypeWithoutWritePolicy_IsWritten()
    {
        var h = new Harness();
        h.YamlReturns(Dto(OpenNoteType, "x"));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Insert, WithoutRoles());

        Assert.Single(h.Written);
        Assert.Equal(0, h.Warnings("fail closed"));
    }

    // ---- AB#10108: association edges (an edge is a write of its origin) ----

    [Fact]
    public async Task OwnedOnlyCaller_EdgeFromAForeignRecord_IsRefused_NoEdgeWrittenOrDeleted()
    {
        // Abuse case 3: the file carries the foreign record only to hang an edge on it (owner value left as is).
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        var targetId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser);
        h.StoreOwnedNote(targetId, Caller, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(OwnedNoteType, OtherUser, foreignId), targetId, OpenNoteType));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
        h.NoEdgeMayBeWrittenOrDeleted();
    }

    [Fact]
    public async Task CallerWithoutWriteGrant_EdgeFromADeniedType_IsRefused_NoEdgeWrittenOrDeleted()
    {
        var h = new Harness();
        var targetId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(targetId, Caller, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(ClosedType, "x"), targetId, OpenNoteType));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
        h.NoEdgeMayBeWrittenOrDeleted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_EdgeFromAnOwnRecord_IsWritten()
    {
        var h = new Harness();
        var ownId = OctoObjectId.GenerateNewId();
        var targetId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(ownId, Caller);
        h.StoreOwnedNote(targetId, Caller, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(OwnedNoteType, Caller, ownId), targetId, OpenNoteType));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        Assert.Single(h.Written);
        var edge = Assert.Single(h.WrittenEdges);
        Assert.Equal(ownId, edge.OriginRtId);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustHaveHappenedOnceExactly();
    }

    // Abuse case 3, to-one replace: an Upsert that points a to-one role at another target deletes the stored edge
    // (ReplaceToOneAssociationsAsync). The own-record test shows the harness reaches that delete; the refused cases
    // show the decision comes before it.

    [Fact]
    public async Task OwnedOnlyCaller_ToOneEdgeOfAForeignRecordPointedElsewhere_IsRefused_StoredEdgeNotDeleted()
    {
        var h = new Harness();
        var foreignId = OctoObjectId.GenerateNewId();
        var oldTarget = OctoObjectId.GenerateNewId();
        var newTarget = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(foreignId, OtherUser);
        h.StoreOwnedNote(oldTarget, Caller, OpenNoteType);
        h.StoreOwnedNote(newTarget, Caller, OpenNoteType);
        h.StorePointsToEdge(foreignId, OwnedNoteType, oldTarget, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(OwnedNoteType, OtherUser, foreignId), newTarget, OpenNoteType, PointsToRole));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
        h.NoEdgeMayBeWrittenOrDeleted();
    }

    [Fact]
    public async Task CallerWithoutWriteGrant_ToOneEdgeOfADeniedTypePointedElsewhere_IsRefused_StoredEdgeNotDeleted()
    {
        var h = new Harness();
        var closedId = OctoObjectId.GenerateNewId();
        var oldTarget = OctoObjectId.GenerateNewId();
        var newTarget = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(oldTarget, Caller, OpenNoteType);
        h.StoreOwnedNote(newTarget, Caller, OpenNoteType);
        h.StorePointsToEdge(closedId, ClosedType, oldTarget, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(ClosedType, "x", closedId), newTarget, OpenNoteType, PointsToRole));

        var ex = await Assert.ThrowsAsync<ExchangeException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        Assert.Equal(4973, ex.MessageNumber);
        h.NothingMayBeCommitted();
        h.NoEdgeMayBeWrittenOrDeleted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_ToOneEdgeOfAnOwnRecordPointedElsewhere_ReplacesTheStoredEdge()
    {
        var h = new Harness();
        var ownId = OctoObjectId.GenerateNewId();
        var oldTarget = OctoObjectId.GenerateNewId();
        var newTarget = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(ownId, Caller);
        h.StoreOwnedNote(oldTarget, Caller, OpenNoteType);
        h.StoreOwnedNote(newTarget, Caller, OpenNoteType);
        var stale = h.StorePointsToEdge(ownId, OwnedNoteType, oldTarget, OpenNoteType);
        h.YamlReturns(WithEdge(Dto(OwnedNoteType, Caller, ownId), newTarget, OpenNoteType, PointsToRole));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        A.CallTo(() => h.Repository.DeleteRtAssociationsByIdAsync(A<IOctoSession>._,
                A<IEnumerable<OctoObjectId>>.That.Matches(ids => ids.SequenceEqual(new[] { stale.AssociationId }))))
            .MustHaveHappenedOnceExactly();
        var edge = Assert.Single(h.WrittenEdges);
        Assert.Equal(newTarget, edge.TargetRtId);
        A.CallTo(() => h.Session.CommitTransactionAsync()).MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(ClosedType, null, false)] // Denied origin type
    [InlineData(OwnedNoteType, OtherUser, false)] // foreign record under an owned-only grant
    [InlineData(OwnedNoteType, null, false)] // owned-only origin without a stored record has no owner
    [InlineData(OwnedNoteType, ForeignNoteType, false)] // origin stored as another type
    [InlineData(OwnedNoteType, Caller, true)] // own record
    public async Task Enforcer_EdgeWhoseOriginIsNotInTheBulk_IsJudgedAsAWriteOfTheOrigin(string originType,
        string? storedOwnerOrType, bool allowed)
    {
        var h = new Harness();
        var originId = OctoObjectId.GenerateNewId();
        if (storedOwnerOrType == ForeignNoteType)
        {
            h.StoreOwnedNote(originId, Caller, ForeignNoteType);
        }
        else if (storedOwnerOrType != null)
        {
            h.StoreOwnedNote(originId, storedOwnerOrType, originType);
        }

        var enforcer = await ImportDataPolicyEnforcer.TryCreateAsync(h.Logger, h.CkCache, h.Resolver, null,
            h.Repository, WithRoles(OwnedRole));
        var edge = new RtAssociation
        {
            AssociationRoleId = RelatedRole, OriginRtId = originId, OriginCkTypeId = Rt(originType),
            TargetRtId = OctoObjectId.GenerateNewId(), TargetCkTypeId = Rt(OpenNoteType)
        };

        var check = () => enforcer!.CheckAsync(h.Session, h.Repository, [], [edge]);

        if (allowed)
        {
            await check();
        }
        else
        {
            var ex = await Assert.ThrowsAsync<ExchangeException>(check);
            Assert.Equal(4973, ex.MessageNumber);
        }
    }

    // ---- AB#10108: collection roots, derived types, batched reads ----

    [Fact]
    public async Task OwnedOnlyCaller_StoredDerivedRecordImportedUnderItsBaseType_IsRefused()
    {
        // AB#10489: an upsert under the base type would replace the derived record with a record of the base type, past
        // the derived type's own restrictions; it must name the stored type.
        var h = new Harness();
        var ownId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(ownId, Caller, OwnedSubType);
        h.YamlReturns(Dto(OwnedBaseType, Caller, ownId));

        await Assert.ThrowsAsync<RuntimeRepositoryException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_StoredRecordWithoutCkTypeId_IsRefused()
    {
        // AB#10489: a stored record whose type cannot be judged is never overwritten by a caller (fail closed).
        var h = new Harness();
        var ownId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(ownId, Caller, OwnedBaseType);
        h.Stored[0].CkTypeId = null;
        h.YamlReturns(Dto(OwnedBaseType, Caller, ownId));

        await Assert.ThrowsAsync<RuntimeRepositoryException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task Caller_CollectionHoldingOnlyTheImportedSubtree_ReadsTheStoredRecordsOnce_ForTheExactTypeCheck()
    {
        // Doc is a collection root whose only derived type is unprotected too: the data-policy check has nothing to judge
        // from the stored record. Doc has a derived type, so the stored-type check of an upsert (AB#10489: an existing
        // record must be stored as exactly the named type) reads the records once, in one batch.
        var h = new Harness();
        h.YamlReturns(Dto(DocType, "a"), Dto(DocType, "b"));

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        Assert.Equal(2, h.Written.Count);
        A.CallTo(() => h.Repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
            A<IReadOnlyCollection<OctoObjectId>>._)).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Caller_StoredRecordOfAStricterDerivedType_ImportedUnderItsOpenBaseType_IsRefused()
    {
        // The stricter level of the imported and the stored derived type wins.
        var h = new Harness();
        var lockedId = OctoObjectId.GenerateNewId();
        h.StoreOwnedNote(lockedId, OtherUser, LockedSubType);
        h.YamlReturns(Dto(PlainBaseType, Caller, lockedId), Dto(PlainBaseType, Caller));

        // AB#10489: an upsert names the exact type it writes, so a record stored as a derived type is refused before
        // the data-policy check, answered like a missing entity.
        await Assert.ThrowsAsync<RuntimeRepositoryException>(() => h.CreateCommand().ImportAsCallerAsync(h.Repository,
            TempFile(), ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, WithRoles(OwnedRole)));

        h.NothingMayBeCommitted();
    }

    [Fact]
    public async Task OwnedOnlyCaller_StoredRecordsAreReadOncePerTypeAndBulk()
    {
        var h = new Harness();
        var ids = Enumerable.Range(0, 5).Select(_ => OctoObjectId.GenerateNewId()).ToList();
        foreach (var id in ids)
        {
            h.StoreOwnedNote(id, Caller);
        }

        h.YamlReturns(ids.Select(id => Dto(OwnedNoteType, Caller, id)).ToArray());

        await h.CreateCommand().ImportAsCallerAsync(h.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert, WithRoles(OwnedRole));

        Assert.Equal(5, h.Written.Count);
        // One batched read of the data-policy check and one of the stored-type step (AB#10489; the types of this harness
        // have no resolvable collection root, so they count as sharing their collection) - never one per entity.
        A.CallTo(() => h.Repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
            A<IReadOnlyCollection<OctoObjectId>>._)).MustHaveHappenedTwiceExactly();
        A.CallTo(() => h.Repository.GetRtEntityByRtIdAsync(A<IOctoSession>._, A<RtEntityId>._))
            .MustNotHaveHappened();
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
