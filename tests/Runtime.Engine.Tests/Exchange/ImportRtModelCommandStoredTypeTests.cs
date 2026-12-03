using System.Diagnostics.Metrics;
using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     AB#10489: a user-initiated RT import (caller path; it writes on a system session) cannot overwrite an entity, or
///     attach an association edge to one, whose rtId is stored as a type outside the named type: naming the unguarded
///     <c>Test/Open</c> with the rtId of a stored <c>Test/Guarded</c> (same collection) fails the import, answered like
///     a missing entity, before that bulk is written. The system path (no caller) is not checked.
/// </summary>
public class ImportRtModelCommandStoredTypeTests : IDisposable
{
    private const string Tenant = "tenant1";
    private const string Model = "Test-1.0.0";
    private const string RootType = "Test/ConfigRoot";
    private const string GuardedType = "Test/Guarded";
    private const string OpenType = "Test/Open";

    private static readonly RtImportCallerContext User = RtImportCallerContext.UserInitiated("user-1");

    private readonly List<string> _tempFiles = [];
    private readonly IRuntimeRepository _repository = A.Fake<IRuntimeRepository>();
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly IDataPermissionResolver _resolver = A.Fake<IDataPermissionResolver>();
    private readonly IRtYamlSerializer _yaml = A.Fake<IRtYamlSerializer>();
    private readonly IRtJsonSerializer _json = A.Fake<IRtJsonSerializer>();
    private readonly IOctoSession _session = A.Fake<IOctoSession>();
    private readonly Dictionary<OctoObjectId, RtEntity> _stored = new();

    public ImportRtModelCommandStoredTypeTests()
    {
        A.CallTo(() => _repository.TenantId).Returns(Tenant);
        A.CallTo(() => _repository.GetSessionAsync()).Returns(Task.FromResult(_session));
        A.CallTo(() => _resolver.GetPolicyTableAsync(A<IRuntimeRepository>._))
            .Returns(Task.FromResult(new RtDataPolicyTable([])));
        A.CallTo(() => _resolver.DefaultWritePolicy).Returns(RtDefaultWritePolicy.Off);
        A.CallTo(() => _cache.IsTenantLoaded(Tenant)).Returns(true);
        A.CallTo(() => _cache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
            .Returns(new List<CkModelIdVersionRange>());
        A.CallTo(() => _repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
            .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                OctoObjectId.GenerateNewId())));
        A.CallTo(() => _repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                A<IReadOnlyCollection<OctoObjectId>>._))
            .ReturnsLazily(call => Task.FromResult<IReadOnlyList<RtEntity>>(call
                .GetArgument<IReadOnlyCollection<OctoObjectId>>(2)!.Where(_stored.ContainsKey)
                .Select(id => _stored[id]).ToList()));
        RegisterSharedCollection();
    }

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

    private static RtCkId<CkTypeId> Rt(string id) => new(id);

    private static CkId<CkTypeId> Ck(string rtId) => new(rtId.Replace("Test/", $"{Model}/"));

    private static CkTypeAttributeGraph NameAttr()
    {
        var attrId = new CkId<CkAttributeId>($"{Model}/Name");
        return new CkTypeAttributeGraph(attrId,
            new CkTypeAttributeDto { CkAttributeId = attrId, AttributeName = "Name", IsOptional = true },
            new CkAttributeGraph(attrId, new CkAttributeDto { AttributeId = "Name", ValueType = AttributeValueTypesDto.String }));
    }

    private void RegisterSharedCollection()
    {
        var name = NameAttr();
        CkTypeGraph Concrete(string rtId, CkTypeWriteAccessDto? writeAccess) =>
            new(Ck(rtId), isAbstract: false, isFinal: false, isCollectionRoot: false,
                baseTypes: [new CkGraphTypeInheritance(Ck(rtId), Ck(RootType), 0)],
                derivedFromCkTypeId: Ck(RootType), definingCollectionRootCkTypeId: Ck(RootType), derivedTypes: [],
                definedAttributes: [],
                allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
                indexes: [], associations: new CkGraphDirectedAssociations([]), description: rtId,
                enableChangeStreamPreAndPostImages: false, writeAccess: writeAccess);

        var guarded = Concrete(GuardedType, new CkTypeWriteAccessDto { Channels = ["System.Ai/AgentHostTools"] });
        var open = Concrete(OpenType, null);
        var root = new CkTypeGraph(Ck(RootType), isAbstract: true, isFinal: false, isCollectionRoot: true,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: Ck(RootType),
            derivedTypes:
            [
                new CkGraphTypeInheritance(guarded.CkTypeId, Ck(RootType), 0),
                new CkGraphTypeInheritance(open.CkTypeId, Ck(RootType), 0)
            ],
            definedAttributes: [], allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(),
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: RootType,
            enableChangeStreamPreAndPostImages: false);
        foreach (var graph in new[] { root, guarded, open })
        {
            var rtId = graph.CkTypeId.ToRtCkId();
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => _cache.GetRtCkType(Tenant, rtId)).Returns(graph);
            A.CallTo(() => _cache.TryGetRtCkType(Tenant, rtId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
            A.CallTo(() => _cache.TryGetCkType(Tenant, graph.CkTypeId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        A.CallTo(() => _cache.GetCkTypes(Tenant)).Returns([root, guarded, open]);
    }

    private ImportRtModelCommand Command() =>
        new(NullLogger<ImportRtModelCommand>.Instance, _cache, _yaml, _json, A.Fake<IRtImportAuditTrail>(),
            new RtImportOptions(), _resolver, A.Fake<IAuditEventSink>());

    private RtEntity StoreGuarded()
    {
        var entity = new RtEntity(Rt(GuardedType), OctoObjectId.GenerateNewId());
        entity.SetAttributeRawValue("Name", "stored");
        _stored[entity.RtId] = entity;
        return entity;
    }

    private static RtEntityTcDto Dto(string ckType, OctoObjectId rtId)
    {
        var dto = new RtEntityTcDto { RtId = rtId, CkTypeId = Rt(ckType) };
        dto.Attributes.Add(new RtAttributeTcDto { Id = new CkId<CkAttributeId>($"{Model}/Name").ToRtCkId(), Value = "x" });
        return dto;
    }

    private void YamlReturns(params RtEntityTcDto[] entities) =>
        A.CallTo(() => _yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .Returns(Task.FromResult(new RtModelRootTcDto { Entities = entities.ToList() }));

    private void JsonReturnsBulks(params RtEntityTcDto[][] bulks) =>
        A.CallTo(() => _json.DeserializeStreamAsync(A<Stream>._, A<CancellationToken?>._))
            .ReturnsLazily(() => Task.FromResult<IRtDeserializeStream>(new FakeRtDeserializeStream(bulks)));

    private void AssertNothingWritten()
    {
        A.CallTo(() => _repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
        A.CallTo(() => _repository.BulkRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtAssociation>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
        A.CallTo(() => _session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Theory]
    [InlineData(ExchangeMimeTypes.MimeTypeYaml)]
    [InlineData("application/json")]
    public async Task UpsertNamedAsTheSibling_FailsLikeAMissingEntity_AndWritesNothing(string contentType)
    {
        var guarded = StoreGuarded();
        var siblingDto = Dto(OpenType, guarded.RtId);
        YamlReturns(siblingDto);
        JsonReturnsBulks([siblingDto]);

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            contentType, ImportStrategy.Upsert, User));

        var notFound = Assert.IsType<RuntimeRepositoryException>(exception);
        Assert.Contains(guarded.RtId.ToString(), notFound.Message);
        AssertNothingWritten();
    }

    [Fact]
    public async Task AssociationTargetNamedAsTheSibling_FailsBeforeTheWrite()
    {
        var guarded = StoreGuarded();
        var origin = Dto(OpenType, OctoObjectId.GenerateNewId());
        origin.Associations =
        [
            new RtAssociationTcDto
            {
                RoleId = new RtCkId<CkAssociationRoleId>("Test/Related"), TargetRtId = guarded.RtId,
                TargetCkTypeId = Rt(OpenType)
            }
        ];
        YamlReturns(origin);

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, User));

        Assert.IsType<RuntimeRepositoryException>(exception);
        AssertNothingWritten();
    }

    [Fact]
    public async Task UpsertNamedAsTheStoredType_PassesTheStoredTypeStep()
    {
        // The control: the stored-type step admits the stored type; writeAccess then judges it (message 144).
        var guarded = StoreGuarded();
        YamlReturns(Dto(GuardedType, guarded.RtId));

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, User));

        var refused = Assert.IsType<ExchangeException>(exception);
        Assert.Equal(144, refused.MessageNumber);
    }

    [Fact]
    public async Task Json_ALaterBulkNamedAsTheSibling_FailsTheImport_WithoutACommit()
    {
        // The JSON import judges each bulk before it is written, inside the one transaction of the import: a refused
        // second bulk fails the import before the commit, so the first bulk is rolled back with it.
        var guarded = StoreGuarded();
        JsonReturnsBulks([Dto(OpenType, OctoObjectId.GenerateNewId())], [Dto(OpenType, guarded.RtId)]);

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            "application/json", ImportStrategy.Upsert, User));

        Assert.IsType<RuntimeRepositoryException>(exception);
        A.CallTo(() => _repository.BulkInsertRtEntitiesAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntity>>.That.Matches(entities => entities.Any(e => e.RtId == guarded.RtId)),
                A<BulkOperationOptions>._))
            .MustNotHaveHappened();
        A.CallTo(() => _session.CommitTransactionAsync()).MustNotHaveHappened();
    }

    [Fact]
    public async Task AssociationTargetOfATypeTheCacheDoesNotKnow_FailsClosed()
    {
        var origin = Dto(OpenType, OctoObjectId.GenerateNewId());
        origin.Associations =
        [
            new RtAssociationTcDto
            {
                RoleId = new RtCkId<CkAssociationRoleId>("Test/Related"), TargetRtId = OctoObjectId.GenerateNewId(),
                TargetCkTypeId = Rt("Test/NotInTheCache")
            }
        ];
        YamlReturns(origin);

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            ExchangeMimeTypes.MimeTypeYaml, ImportStrategy.Upsert, User));

        Assert.IsType<RuntimeRepositoryException>(exception);
        AssertNothingWritten();
    }
    [Theory]
    [InlineData(ExchangeMimeTypes.MimeTypeYaml, false)]
    [InlineData(ExchangeMimeTypes.MimeTypeYaml, true)]
    [InlineData("application/json", false)]
    [InlineData("application/json", true)]
    public async Task EntityOrAssociationTargetWithoutACkTypeId_FailsClosed_IsCounted_AndWritesNothing(
        string contentType, bool atTheAssociationTarget)
    {
        // Tyr (PR #411, medium 2): an import entity or edge target without a type used to be skipped by the
        // stored-type step. It cannot be judged against the type its rtId is stored as, so the import is refused.
        var guarded = StoreGuarded();
        RtEntityTcDto dto;
        if (atTheAssociationTarget)
        {
            dto = Dto(OpenType, OctoObjectId.GenerateNewId());
            dto.Associations =
            [
                new RtAssociationTcDto
                {
                    RoleId = new RtCkId<CkAssociationRoleId>("Test/Related"), TargetRtId = guarded.RtId,
                    TargetCkTypeId = null!
                }
            ];
        }
        else
        {
            dto = Dto(OpenType, guarded.RtId);
            dto.CkTypeId = null!;
        }

        YamlReturns(dto);
        JsonReturnsBulks([dto]);
        var measurements = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DataPermissionAudit.MeterName &&
                instrument.Name == StoredTypeWriteRefusals.MetricName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var tagArray = tags.ToArray();
            lock (measurements)
            {
                measurements.Add($"{tagArray.Single(t => t.Key == "path").Value}/" +
                                 $"{tagArray.Single(t => t.Key == "reason").Value}");
            }
        });
        listener.Start();

        var exception = await Record.ExceptionAsync(() => Command().ImportAsCallerAsync(_repository, TempFile(),
            contentType, ImportStrategy.Upsert, User));

        var refused = Assert.IsType<RuntimeRepositoryException>(exception);
        Assert.Contains("names no CK type", refused.Message);
        AssertNothingWritten();
        Assert.Contains($"{StoredTypeWriteRefusals.Paths.RtImport}/{StoredTypeWriteRefusals.Reasons.UntypedTarget}",
            measurements);
    }
}
