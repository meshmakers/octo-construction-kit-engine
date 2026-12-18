using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Tests.Secrets;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     The replacement writer sets on the repository's write paths: the write funnel (GraphQL generic and typed
///     mutations, MCP CRUD tools, and the mesh adapter's ApplyChanges with the pipeline identity all write through it),
///     association changes, filter writes and the bulk import. A DataModelManagement-only caller is refused with message
///     179 before anything reaches the persistence layer; CommunicationManagement writes; AuditOnly lets the write pass
///     and publishes the would-be refusal.
/// </summary>
public class DefaultWriteTypeWriterSetRepositoryTests
{
    private const string DataModelManagement = "DataModelManagement";
    private const string Development = "Development";
    private const string CommunicationManagement = "CommunicationManagement";
    private const string TenantManagement = "TenantManagement";

    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly IBulkRtMutation _mutation = A.Fake<IBulkRtMutation>();
    private readonly IRepositoryDataSource _dataSource = A.Fake<IRepositoryDataSource>();
    private readonly IDataSourceCollection<OctoObjectId, RtEntity> _collection =
        A.Fake<IDataSourceCollection<OctoObjectId, RtEntity>>();
    private readonly IAuditEventSink _sink = A.Fake<IAuditEventSink>();
    private readonly List<AuditEvent> _events = [];

    public DefaultWriteTypeWriterSetRepositoryTests()
    {
        Register(_cache, SecretTestModel.TenantId);
        A.CallTo(() => _cache.IsTenantLoaded(SecretTestModel.TenantId)).Returns(true);
        A.CallTo(() => _dataSource.TenantId).Returns(SecretTestModel.TenantId);
        A.CallTo(() => _dataSource.GetRtCollection<RtEntity>(A<ConstructionKit.Contracts.DependencyGraph.CkTypeGraph>._))
            .Returns(_collection);
        A.CallTo(() => _sink.PublishAsync(A<AuditEvent>._, A<CancellationToken>._))
            .Invokes(call => _events.Add(call.GetArgument<AuditEvent>(0)!));
    }

    private RuntimeRepositoryBase Repository(RtDefaultWriteMode typeRolesMode = RtDefaultWriteMode.Enforce)
    {
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).Returns(PolicyTable());
        A.CallTo(() => resolver.DefaultWritePolicy).Returns(new RtDefaultWritePolicy(RtDefaultWriteMode.Enforce,
            RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel,
            RtDefaultWritePolicy.DefaultRolesByType, typeRolesMode));
        return new SecretBypassWritePathTests.StubRepository(_cache, _dataSource, _mutation, resolver, _sink);
    }

    private static IOctoSession Session(RtSecurityContext context)
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(context);
        return session;
    }

    private static List<IEntityUpdateInfo<RtEntity>> Insert(string type) =>
        [EntityUpdateInfo<RtEntity>.CreateInsert(Rt(type), new RtEntity(Rt(type), OctoObjectId.GenerateNewId()))];

    private static List<IEntityUpdateInfo<RtEntity>> Update(string type)
    {
        var rtId = OctoObjectId.GenerateNewId();
        return [EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(Rt(type), rtId), new RtEntity(Rt(type), rtId))];
    }

    private static Task ApplyAsync(RuntimeRepositoryBase repository, IOctoSession session,
        List<IEntityUpdateInfo<RtEntity>> updates, List<AssociationUpdateInfo>? associations = null) =>
        repository.ApplyChangesAsync(session, updates, associations ?? [], new DeleteOptions(), new OperationResult());

    private void AssertPersisted(bool persisted)
    {
        var call = A.CallTo(() => _mutation.ApplyChangesAsync(A<IOctoSession>._, A<IRepositoryDataSource>._,
            A<ICkCacheService>._, A<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>._,
            A<IReadOnlyList<AssociationUpdateInfo>>._, A<BulkRtMutationOptions>._, A<OperationResult>._));
        if (persisted)
        {
            call.MustHaveHappenedOnceExactly();
        }
        else
        {
            call.MustNotHaveHappened();
        }
    }

    private static void Assert179(RuntimeRepositoryException exception, string type)
    {
        var message = Assert.Single(exception.OperationResult.Messages);
        Assert.Equal(179, message.MessageNumber);
        Assert.Equal(type, message.Parameters["ckTypeId"]);
    }

    // Abuse cases 1 and 3 at the engine: the write funnel GraphQL and the MCP CRUD tools write through.
    [Fact]
    public async Task Enforce_DataModelManagementUpdateOfAnApplication_IsRefusedWith179_AndNothingIsWritten()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller(DataModelManagement)), Update(ApplicationType)));

        Assert179(ex, ApplicationType);
        AssertPersisted(false);
    }

    // Abuse case 4: the mesh adapter writes with the pipeline identity it verified (RtSecurityContext.ForUser with the
    // identity's roles, MeshEtlContext / PipelineIdentityResolver).
    [Fact]
    public async Task Enforce_MeshAdapterPipelineIdentityWithDataModelManagement_IsRefused()
    {
        var pipelineIdentity = RtSecurityContext.ForUser("pipeline-service-account", [DataModelManagement]);

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(pipelineIdentity), Insert(ServiceAccountType)));

        Assert179(ex, ServiceAccountType);
        AssertPersisted(false);
    }

    [Fact]
    public async Task Enforce_DeleteOfADeploymentSite_IsRefusedBeforeTheEntityIsRead()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().DeleteOneRtEntityByRtIdAsync(Session(Caller(DataModelManagement)), Rt(DeploymentSiteType),
                OctoObjectId.GenerateNewId(), new DeleteOptions()));

        Assert179(ex, DeploymentSiteType);
        AssertPersisted(false);
    }

    [Fact]
    public async Task Enforce_AssociationToAHelmRepository_IsRefused()
    {
        var association = AssociationUpdateInfo.CreateInsert(
            new RtEntityId(Rt(MqttConfigurationType), OctoObjectId.GenerateNewId()),
            new RtEntityId(Rt(HelmRepositoryType), OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("System/Related"));

        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller(DataModelManagement)), [], [association]));

        Assert179(ex, HelmRepositoryType);
        AssertPersisted(false);
    }

    private RuntimeRepositoryBase AuditOnlyClusterRepository()
    {
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).Returns(PolicyTable());
        A.CallTo(() => resolver.DefaultWritePolicy).Returns(new RtDefaultWriteOptions().ToPolicy());
        return new SecretBypassWritePathTests.StubRepository(_cache, _dataSource, _mutation, resolver, _sink);
    }

    public static TheoryData<string, string> TokenDecidingTypesAndPipelineEditorRoles()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in new[] { CommunicationAiConfigurationType, McpConfigurationType, ServiceAccountType })
        {
            data.Add(type, Development);
            data.Add(type, DataModelManagement);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(TokenDecidingTypesAndPipelineEditorRoles))]
    public async Task AuditOnlyCluster_UsesLinkOfAPipelineToATokenDecidingConfiguration_IsRefused(string type,
        string pipelineEditorRole)
    {
        var usesLink = AssociationUpdateInfo.CreateInsert(
            new RtEntityId(Rt(PipelineType), OctoObjectId.GenerateNewId()),
            new RtEntityId(Rt(type), OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("System.Communication/Uses"));

        var refusal = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(AuditOnlyClusterRepository(), Session(Caller(pipelineEditorRole)), [], [usesLink]));

        Assert179(refusal, type);
        AssertPersisted(false);
    }

    [Theory]
    [MemberData(nameof(TokenDecidingTypesAndPipelineEditorRoles))]
    public async Task AuditOnlyCluster_CreateOfATokenDecidingConfiguration_ByAPipelineEditor_IsRefused(string type,
        string pipelineEditorRole)
    {
        var refusal = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(AuditOnlyClusterRepository(), Session(Caller(pipelineEditorRole)), Insert(type)));

        Assert179(refusal, type);
        AssertPersisted(false);
    }

    [Theory]
    [InlineData(Development)]
    [InlineData(DataModelManagement)]
    public async Task AuditOnlyCluster_WriteOfAssignedRoleNames_ByAPipelineEditor_IsRefused(string pipelineEditorRole)
    {
        var serviceAccountRtId = OctoObjectId.GenerateNewId();
        var serviceAccount = new RtEntity(Rt(ServiceAccountType), serviceAccountRtId);
        serviceAccount.SetAttributeValue("AssignedRoleNames", AttributeValueTypesDto.StringArray,
            new List<string> { "EnergyCommunityManagement" });
        List<IEntityUpdateInfo<RtEntity>> roleUpdate =
            [EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(Rt(ServiceAccountType), serviceAccountRtId),
                serviceAccount)];

        var refusal = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(AuditOnlyClusterRepository(), Session(Caller(pipelineEditorRole)), roleUpdate));

        Assert179(refusal, ServiceAccountType);
        AssertPersisted(false);
    }

    [Theory]
    [InlineData(CommunicationManagement)]
    [InlineData(TenantManagement)]
    public async Task AuditOnlyCluster_UsesLinkToAServiceAccount_ByCommunicationOrTenantManagement_IsWritten(
        string role)
    {
        var usesLink = AssociationUpdateInfo.CreateInsert(
            new RtEntityId(Rt(PipelineType), OctoObjectId.GenerateNewId()),
            new RtEntityId(Rt(ServiceAccountType), OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("System.Communication/Uses"));

        await ApplyAsync(AuditOnlyClusterRepository(), Session(Caller(role)), [], [usesLink]);

        AssertPersisted(true);
    }

    [Fact]
    public async Task Enforce_FilterWriteOfAWorkload_IsRefused()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().UpdateManyRtEntityAsync(Session(Caller(DataModelManagement)), FieldFilterCriteria.Create(),
                new RtEntity(Rt(AdapterType), OctoObjectId.GenerateNewId())));

        Assert179(ex, AdapterType);
    }

    [Fact]
    public async Task Enforce_BulkImportOfAWorkload_IsRefusedBeforeAnythingIsImported()
    {
        await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().BulkInsertRtEntitiesAsync(Session(Caller(DataModelManagement)),
                [new RtEntity(Rt(AdapterPoolType), OctoObjectId.GenerateNewId())], new BulkOperationOptions()));

        A.CallTo(() => _collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
    }

    // Review round 1, finding 1 at the repository: the broad rule in AuditOnly, the communication entries enforced (the
    // asset repository's lower bound), a caller without any broad role; a filter write and a delete name the base type
    // DeployableEntity and could reach a workload: refused with 179, nothing written.
    [Fact]
    public async Task BroadAuditOnly_EnforcedEntries_BaseTypeFilterWriteAndDelete_AreRefused()
    {
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).Returns(PolicyTable());
        A.CallTo(() => resolver.DefaultWritePolicy).Returns(new RtDefaultWritePolicy(RtDefaultWriteMode.AuditOnly,
            RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel,
            RtDefaultWritePolicy.DefaultRolesByType, RtDefaultWriteMode.AuditOnly,
            RtDefaultWritePolicy.DefaultRolesByType.Keys.ToDictionary(k => k, _ => RtDefaultWriteMode.Enforce)));
        var repository = new SecretBypassWritePathTests.StubRepository(_cache, _dataSource, _mutation, resolver, _sink);
        var session = Session(Caller("DashboardManagement"));

        var filterWrite = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            repository.UpdateManyRtEntityAsync(session, FieldFilterCriteria.Create(),
                new RtEntity(Rt(DeployableEntityType), OctoObjectId.GenerateNewId())));
        var delete = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            repository.DeleteOneRtEntityByRtIdAsync(session, Rt(DeployableEntityType), OctoObjectId.GenerateNewId(),
                new DeleteOptions()));

        Assert.Equal(179, Assert.Single(filterWrite.OperationResult.Messages).MessageNumber);
        Assert.Equal(179, Assert.Single(delete.OperationResult.Messages).MessageNumber);
        AssertPersisted(false);
    }

    [Theory]
    [InlineData("CommunicationManagement")]
    [InlineData("TenantManagement")]
    public async Task Enforce_CommunicationOrTenantManagement_Writes(string role)
    {
        await ApplyAsync(Repository(), Session(Caller(role)), Update(ApplicationType));

        AssertPersisted(true);
    }

    [Fact]
    public async Task Enforce_BroadWriterOnAnUnguardedCommunicationType_Writes()
    {
        await ApplyAsync(Repository(), Session(Caller(DataModelManagement)), Insert(MqttConfigurationType));

        AssertPersisted(true);
    }

    [Fact]
    public async Task AuditOnly_LetsTheWritePass_AndPublishesTheWouldBeRefusal()
    {
        await ApplyAsync(Repository(RtDefaultWriteMode.AuditOnly), Session(Caller(DataModelManagement)),
            Update(AdapterType));

        AssertPersisted(true);
        var auditEvent = Assert.Single(_events);
        Assert.Equal(DataPermissionAudit.DefaultWriteViolationCategory, auditEvent.Category);
        Assert.Equal(AdapterType, auditEvent.Metadata!["CkTypeId"]);
    }

    // The decision counter: one count per refused (denied) and would-be refused (would_deny) write, labelled with the
    // writer set, never tenant, subject or type. Other tests may count in parallel, so the assertion is "contains".
    [Fact]
    public async Task DecisionCounter_CountsDeniedAndWouldDeny_WithTheTypeWriterSet_AndNoIdentifyingLabels()
    {
        var measurements = new List<string>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == DataPermissionAudit.MeterName &&
                instrument.Name == DataPermissionAudit.DefaultWriteDecisionsMetricName)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            var tagArray = tags.ToArray();
            lock (measurements)
            {
                measurements.Add(string.Join(",", tagArray.OrderBy(t => t.Key).Select(t => $"{t.Key}={t.Value}")));
            }
        });
        listener.Start();

        await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller(DataModelManagement)), Update(ApplicationType)));
        await ApplyAsync(Repository(RtDefaultWriteMode.AuditOnly), Session(Caller(DataModelManagement)),
            Update(ApplicationType));

        lock (measurements)
        {
            Assert.Contains("operation=update,outcome=denied,path=write funnel,principal_kind=Client,writer_set=type",
                measurements);
            Assert.Contains(
                "operation=update,outcome=would_deny,path=write funnel,principal_kind=Client,writer_set=type",
                measurements);
            Assert.DoesNotContain(measurements, m => m.Contains("tenant") || m.Contains("subject") ||
                                                     m.Contains("System.Communication"));
        }
    }

    [Fact]
    public async Task SystemSession_KeepsItsBypass()
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(RtSecurityContext.System);

        await ApplyAsync(Repository(), session, Update(ApplicationType));

        AssertPersisted(true);
    }
}
