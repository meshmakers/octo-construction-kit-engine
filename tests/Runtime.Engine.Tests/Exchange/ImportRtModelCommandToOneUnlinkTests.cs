using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Exchange;

/// <summary>
///     Unlinking a token-deciding configuration is judged like linking it: a caller's RT import that re-points a to-one
///     role away from a ServiceAccountConfiguration or AiConfiguration needs a writer role of that configuration, or the
///     import is refused (message 179) before the stored edge is deleted.
/// </summary>
public class ImportRtModelCommandToOneUnlinkTests : IDisposable
{
    private const string Tenant = "tenant1";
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

    private sealed class Harness
    {
        public Harness(RtDefaultWritePolicy policy)
        {
            A.CallTo(() => Repository.TenantId).Returns(Tenant);
            A.CallTo(() => Repository.GetSessionAsync()).Returns(Task.FromResult(Session));
            A.CallTo(() => Resolver.GetPolicyTableAsync(A<IRuntimeRepository>._))
                .Returns(Task.FromResult(PolicyTable()));
            A.CallTo(() => Resolver.DefaultWritePolicy).Returns(policy);
            A.CallTo(() => CkCache.IsTenantLoaded(Tenant)).Returns(true);
            A.CallTo(() => CkCache.EnsureModelIdRanges(Tenant, A<IEnumerable<CkModelIdVersionRange>>._))
                .Returns(new List<CkModelIdVersionRange>());
            Register(CkCache, Tenant);
            RegisterToOneConfigurationRoles(CkCache, Tenant);
            A.CallTo(() => Repository.CreateTransientRtEntityByRtCkIdAsync(A<RtCkId<CkTypeId>>._))
                .ReturnsLazily(call => Task.FromResult(new RtEntity(call.GetArgument<RtCkId<CkTypeId>>(0)!,
                    OctoObjectId.GenerateNewId())));
            A.CallTo(() => Repository.GetRtEntitiesByIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyList<OctoObjectId>>._, A<RtEntityQueryOptions>._, A<int?>._, A<int?>._))
                .ReturnsLazily(call =>
                {
                    var requestedIds = call.GetArgument<IReadOnlyList<OctoObjectId>>(2)!;
                    var requestedType = call.GetArgument<RtCkId<CkTypeId>>(1)!;
                    var found = Stored.Where(entity => requestedIds.Contains(entity.RtId) &&
                                                       entity.CkTypeId!.SemanticVersionedFullName ==
                                                       requestedType.SemanticVersionedFullName).ToList();
                    return Task.FromResult<IResultSet<RtEntity>>(new ResultSet<RtEntity>(found, found.Count, null,
                        null));
                });
            A.CallTo(() => Repository.GetRawRtEntitiesByRtIdAsync(A<IOctoSession>._, A<RtCkId<CkTypeId>>._,
                    A<IReadOnlyCollection<OctoObjectId>>._))
                .ReturnsLazily(call =>
                {
                    var requestedIds = call.GetArgument<IReadOnlyCollection<OctoObjectId>>(2)!;
                    return Task.FromResult<IReadOnlyList<RtEntity>>(Stored
                        .Where(entity => requestedIds.Contains(entity.RtId)).ToList());
                });
            A.CallTo(() => Repository.GetRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtEntityId>>._,
                    A<RtAssociationExtendedQueryOptions>._))
                .ReturnsLazily(call =>
                {
                    var origins = call.GetArgument<IEnumerable<RtEntityId>>(1)!.ToList();
                    var edgesByOrigin = origins.ToDictionary(origin => origin, origin =>
                    {
                        var edges = StoredEdges.Where(edge => edge.OriginRtId == origin.RtId).ToList();
                        return new ResultSet<RtAssociation>(edges, edges.Count, null, null);
                    });
                    return Task.FromResult<IMultipleOriginResultSet<RtAssociation>>(
                        new AssociationMultipleOriginResultSet(edgesByOrigin));
                });
            A.CallTo(() => Repository.BulkRtAssociationsAsync(A<IOctoSession>._, A<IEnumerable<RtAssociation>>._,
                    A<BulkOperationOptions>._))
                .Invokes(call => WrittenEdges.AddRange(call.GetArgument<IEnumerable<RtAssociation>>(1)!));
            A.CallTo(() => Sink.PublishAsync(A<AuditEvent>._, A<CancellationToken>._))
                .Invokes(call => Events.Add(call.GetArgument<AuditEvent>(0)!));
        }

        public IRuntimeRepository Repository { get; } = A.Fake<IRuntimeRepository>();
        public ICkCacheService CkCache { get; } = A.Fake<ICkCacheService>();
        public IDataPermissionResolver Resolver { get; } = A.Fake<IDataPermissionResolver>();
        public IRtYamlSerializer Yaml { get; } = A.Fake<IRtYamlSerializer>();
        public IRtJsonSerializer Json { get; } = A.Fake<IRtJsonSerializer>();
        public IOctoSession Session { get; } = A.Fake<IOctoSession>();
        public List<RtEntity> Stored { get; } = [];
        public List<RtAssociation> StoredEdges { get; } = [];
        public List<RtAssociation> WrittenEdges { get; } = [];
        public IAuditEventSink Sink { get; } = A.Fake<IAuditEventSink>();
        public List<AuditEvent> Events { get; } = [];

        public ImportRtModelCommand CreateCommand() =>
            new(NullLogger<ImportRtModelCommand>.Instance, CkCache, Yaml, Json, A.Fake<IRtImportAuditTrail>(),
                new RtImportOptions(), Resolver, Sink);

        public OctoObjectId Store(string ckType)
        {
            var entity = new RtEntity(Rt(ckType), OctoObjectId.GenerateNewId());
            Stored.Add(entity);
            return entity.RtId;
        }

        public void StoreEdge(OctoObjectId originRtId, string originType, string roleId, OctoObjectId targetRtId,
            string targetType)
        {
            StoredEdges.Add(new RtAssociation
            {
                AssociationId = OctoObjectId.GenerateNewId(),
                AssociationRoleId = new RtCkId<CkAssociationRoleId>(roleId),
                OriginRtId = originRtId, OriginCkTypeId = Rt(originType), TargetRtId = targetRtId,
                TargetCkTypeId = Rt(targetType)
            });
        }

        public Task ImportAsync(RtEntityTcDto entity, bool asYaml, RtImportCallerContext caller, string filePath)
        {
            if (asYaml)
            {
                A.CallTo(() => Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
                    .Returns(Task.FromResult(new RtModelRootTcDto { Entities = [entity] }));
            }
            else
            {
                RtEntityTcDto[][] bulks = [[entity]];
                A.CallTo(() => Json.DeserializeStreamAsync(A<Stream>._, A<CancellationToken?>._))
                    .ReturnsLazily(() => Task.FromResult<IRtDeserializeStream>(new FakeRtDeserializeStream(bulks)));
            }

            var mimeType = asYaml ? ExchangeMimeTypes.MimeTypeYaml : "application/json";
            return CreateCommand().ImportAsCallerAsync(Repository, filePath, mimeType, ImportStrategy.Upsert, caller);
        }

        public void NoEdgeWasWrittenOrDeleted()
        {
            Assert.Empty(WrittenEdges);
            A.CallTo(() => Repository.DeleteRtAssociationsByIdAsync(A<IOctoSession>._,
                A<IEnumerable<OctoObjectId>>._)).MustNotHaveHappened();
            A.CallTo(() => Session.CommitTransactionAsync()).MustNotHaveHappened();
        }

        public void StoredEdgeWasReplaced()
        {
            A.CallTo(() => Repository.DeleteRtAssociationsByIdAsync(A<IOctoSession>._,
                A<IEnumerable<OctoObjectId>>._)).MustHaveHappenedOnceExactly();
            Assert.Single(WrittenEdges);
        }
    }

    private static RtImportCallerContext Caller(params string[] roles) =>
        RtImportCallerContext.UserInitiated("caller-1", RtPrincipalKind.Interactive, roles);

    private static RtDefaultWritePolicy AuditOnlyCluster() => new(RtDefaultWriteMode.AuditOnly,
        RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel);

    private static RtDefaultWritePolicy Cluster(string mode) =>
        mode == "Off" ? RtDefaultWritePolicy.Off : AuditOnlyCluster();

    public static TheoryData<string, bool, string, string, string> RepointCases()
    {
        var cases = new TheoryData<string, bool, string, string, string>();
        foreach (var mode in new[] { "Off", "AuditOnly" })
        {
            foreach (var asYaml in new[] { true, false })
            {
                cases.Add(mode, asYaml, AdapterType, PipelineServiceAccountRole, ServiceAccountType);
                cases.Add(mode, asYaml, AiAgentConfigType, UsesAiConfigurationRole, CommunicationAiConfigurationType);
            }
        }

        return cases;
    }

    private static RtEntityTcDto RepointingOrigin(OctoObjectId originRtId, string originType, string roleId,
        OctoObjectId newTargetRtId) =>
        new()
        {
            RtId = originRtId, CkTypeId = Rt(originType),
            Associations =
            [
                new RtAssociationTcDto
                {
                    RoleId = roleId, TargetRtId = newTargetRtId, TargetCkTypeId = Rt(NotificationType)
                }
            ]
        };

    [Theory]
    [MemberData(nameof(RepointCases))]
    public async Task PipelineEditor_RepointingAwayFromATokenDecidingConfiguration_IsRefused_StoredEdgeKept(
        string clusterMode, bool asYaml, string originType, string roleId, string configurationType)
    {
        var harness = new Harness(Cluster(clusterMode));
        var originRtId = harness.Store(originType);
        var configurationRtId = harness.Store(configurationType);
        var ordinaryTargetRtId = harness.Store(NotificationType);
        harness.StoreEdge(originRtId, originType, roleId, configurationRtId, configurationType);

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => harness.ImportAsync(
            RepointingOrigin(originRtId, originType, roleId, ordinaryTargetRtId), asYaml, Caller("Development"),
            TempFile()));

        Assert.Equal(179, refusal.MessageNumber);
        Assert.Equal(configurationType, Assert.Single(refusal.Messages).Parameters["ckTypeId"]);
        harness.NoEdgeWasWrittenOrDeleted();
    }

    [Theory]
    [MemberData(nameof(RepointCases))]
    public async Task CommunicationManagement_RepointingAwayFromATokenDecidingConfiguration_ReplacesTheEdge(
        string clusterMode, bool asYaml, string originType, string roleId, string configurationType)
    {
        var harness = new Harness(Cluster(clusterMode));
        var originRtId = harness.Store(originType);
        var configurationRtId = harness.Store(configurationType);
        var ordinaryTargetRtId = harness.Store(NotificationType);
        harness.StoreEdge(originRtId, originType, roleId, configurationRtId, configurationType);

        await harness.ImportAsync(RepointingOrigin(originRtId, originType, roleId, ordinaryTargetRtId), asYaml,
            Caller("CommunicationManagement"), TempFile());

        harness.StoredEdgeWasReplaced();
    }

    [Theory]
    [InlineData("Off", true)]
    [InlineData("Off", false)]
    [InlineData("AuditOnly", true)]
    [InlineData("AuditOnly", false)]
    public async Task PipelineEditor_RepointingAwayFromATypeDerivedFromAiConfiguration_IsRefused_StoredEdgeKept(
        string clusterMode, bool asYaml)
    {
        var harness = new Harness(Cluster(clusterMode));
        var originRtId = harness.Store(AiAgentConfigType);
        var derivedConfigurationRtId = harness.Store(DerivedAiConfigurationType);
        var ordinaryTargetRtId = harness.Store(NotificationType);
        harness.StoreEdge(originRtId, AiAgentConfigType, UsesAiConfigurationRole, derivedConfigurationRtId,
            DerivedAiConfigurationType);

        var refusal = await Assert.ThrowsAsync<ExchangeException>(() => harness.ImportAsync(
            RepointingOrigin(originRtId, AiAgentConfigType, UsesAiConfigurationRole, ordinaryTargetRtId), asYaml,
            Caller("Development"), TempFile()));

        Assert.Equal(179, refusal.MessageNumber);
        harness.NoEdgeWasWrittenOrDeleted();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EnforceCluster_RepointingAwayFromAnOrdinaryTypeTheCallerMayNotWrite_ReplacesTheEdgeAsBefore(
        bool asYaml)
    {
        var aiModelWritersOnly = new RtDefaultWritePolicy(RtDefaultWriteMode.Enforce, ["TenantManagement"],
            new Dictionary<string, IReadOnlyList<string>> { ["System.Ai"] = ["Development"] });
        var harness = new Harness(aiModelWritersOnly);
        var originRtId = harness.Store(AiAgentConfigType);
        var ordinaryOldTargetRtId = harness.Store(NotificationType);
        var newTargetRtId = harness.Store(AiConfigurationType);
        harness.StoreEdge(originRtId, AiAgentConfigType, UsesAiConfigurationRole, ordinaryOldTargetRtId,
            NotificationType);
        var repointing = RepointingOrigin(originRtId, AiAgentConfigType, UsesAiConfigurationRole, newTargetRtId);
        repointing.Associations![0].TargetCkTypeId = Rt(AiConfigurationType);

        await harness.ImportAsync(repointing, asYaml, Caller("Development"), TempFile());

        harness.StoredEdgeWasReplaced();
        Assert.Empty(harness.Events);
    }

    [Fact]
    public async Task SystemImport_RepointingAwayFromATokenDecidingConfiguration_ReplacesTheEdgeAsBefore()
    {
        var harness = new Harness(RtDefaultWritePolicy.Off);
        var originRtId = harness.Store(AdapterType);
        var configurationRtId = harness.Store(ServiceAccountType);
        var ordinaryTargetRtId = harness.Store(NotificationType);
        harness.StoreEdge(originRtId, AdapterType, PipelineServiceAccountRole, configurationRtId, ServiceAccountType);
        A.CallTo(() => harness.Yaml.DeserializeAsync(A<Stream>._, A<string>._, A<OperationResult>._))
            .Returns(Task.FromResult(new RtModelRootTcDto
            {
                Entities = [RepointingOrigin(originRtId, AdapterType, PipelineServiceAccountRole, ordinaryTargetRtId)]
            }));

        await harness.CreateCommand().ImportAsync(harness.Repository, TempFile(), ExchangeMimeTypes.MimeTypeYaml,
            ImportStrategy.Upsert);

        harness.StoredEdgeWasReplaced();
    }
}
