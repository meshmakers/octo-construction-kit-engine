using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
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
///     The default writer rule on every write path of the repository: the write funnel (GraphQL typed and generic
///     mutations, CK methods, MCP CRUD tools and the mesh adapter all write through it), association changes, the filter
///     writes and the bulk import. Enforce refuses atomically with message 178 before anything reaches the persistence
///     layer; AuditOnly lets the write pass and publishes one audit event naming subject, principal kind, roles, type,
///     operation and path; Off and system sessions are untouched; a resolver that does not configure the rule (or no
///     resolver at all) runs it in AuditOnly, never Off.
/// </summary>
public class DefaultWriteRepositoryTests
{
    private readonly ICkCacheService _cache = A.Fake<ICkCacheService>();
    private readonly IBulkRtMutation _mutation = A.Fake<IBulkRtMutation>();
    private readonly IRepositoryDataSource _dataSource = A.Fake<IRepositoryDataSource>();
    private readonly IDataSourceCollection<OctoObjectId, RtEntity> _collection =
        A.Fake<IDataSourceCollection<OctoObjectId, RtEntity>>();
    private readonly IAuditEventSink _sink = A.Fake<IAuditEventSink>();
    private readonly List<AuditEvent> _events = [];

    public DefaultWriteRepositoryTests()
    {
        Register(_cache, SecretTestModel.TenantId);
        A.CallTo(() => _cache.IsTenantLoaded(SecretTestModel.TenantId)).Returns(true);
        A.CallTo(() => _dataSource.TenantId).Returns(SecretTestModel.TenantId);
        A.CallTo(() => _dataSource.GetRtCollection<RtEntity>(A<ConstructionKit.Contracts.DependencyGraph.CkTypeGraph>._))
            .Returns(_collection);
        A.CallTo(() => _sink.PublishAsync(A<AuditEvent>._, A<CancellationToken>._))
            .Invokes(call => _events.Add(call.GetArgument<AuditEvent>(0)!));
    }

    private IDataPermissionResolver Resolver(RtDefaultWriteMode? mode)
    {
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(A<IRuntimeRepository>._)).Returns(PolicyTable());
        A.CallTo(() => resolver.DefaultWritePolicy).Returns(mode == null
            ? null
            : new RtDefaultWritePolicy(mode.Value, RtDefaultWritePolicy.DefaultRoles,
                RtDefaultWritePolicy.DefaultRolesByModel));
        return resolver;
    }

    private RuntimeRepositoryBase Repository(RtDefaultWriteMode? mode = RtDefaultWriteMode.Enforce) =>
        new SecretBypassWritePathTests.StubRepository(_cache, _dataSource, _mutation, Resolver(mode), _sink);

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

    private static void Assert178(RuntimeRepositoryException exception, string type)
    {
        var message = Assert.Single(exception.OperationResult.Messages);
        Assert.Equal(178, message.MessageNumber);
        Assert.Equal(type, message.Parameters["ckTypeId"]);
    }

    public static TheoryData<string> OpenTypes() => new(OpenConfigurationTypes);

    // Abuse cases 3, 4: a role-less client creates notification, bot, UI, communication and AI configuration entities.
    [Theory]
    [MemberData(nameof(OpenTypes))]
    public async Task Enforce_RoleLessCreate_IsRefusedWith178_AndNothingIsWritten(string type)
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller()), Insert(type)));

        Assert178(ex, type);
        AssertPersisted(false);
    }

    // Abuse case 2: a role-less client edits the configuration of a running adapter.
    [Fact]
    public async Task Enforce_RoleLessUpdateOfAnAdapter_IsRefused()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller()), Update(AdapterType)));

        Assert178(ex, AdapterType);
        AssertPersisted(false);
    }

    // Abuse case 6: a role-less client deletes a dashboard.
    [Fact]
    public async Task Enforce_RoleLessDelete_IsRefusedBeforeTheEntityIsRead()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().DeleteOneRtEntityByRtIdAsync(Session(Caller()), Rt(DashboardType),
                OctoObjectId.GenerateNewId(), new DeleteOptions()));

        Assert178(ex, DashboardType);
        AssertPersisted(false);
    }

    // Abuse case 5: a client with an unrelated role.
    [Fact]
    public async Task Enforce_UnrelatedRole_IsRefused()
    {
        await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller("FileViewer", HrRole)), Insert(BotJobType)));
        AssertPersisted(false);
    }

    [Fact]
    public async Task Enforce_AssociationChangeAtAnOpenEnd_IsRefused()
    {
        var association = AssociationUpdateInfo.CreateInsert(
            new RtEntityId(Rt(DashboardType), OctoObjectId.GenerateNewId()),
            new RtEntityId(Rt(AdapterType), OctoObjectId.GenerateNewId()), new RtCkId<CkAssociationRoleId>("System/Related"));

        await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller("DashboardManagement")), [], [association]));
        AssertPersisted(false);
    }

    [Fact]
    public async Task Enforce_FilterWrite_IsRefusedBeforeThePersistenceLayer()
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().UpdateManyRtEntityAsync(Session(Caller()), FieldFilterCriteria.Create(),
                new RtEntity(Rt(NotificationType), OctoObjectId.GenerateNewId())));

        Assert178(ex, NotificationType);
    }

    [Fact]
    public async Task Enforce_BulkImport_IsRefusedBeforeAnythingIsImported()
    {
        await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            Repository().BulkInsertRtEntitiesAsync(Session(Caller()),
                [new RtEntity(Rt(AiConfigurationType), OctoObjectId.GenerateNewId())], new BulkOperationOptions()));

        A.CallTo(() => _collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
    }

    [Theory]
    [InlineData("TenantManagement", AdapterType)]
    [InlineData("CommunicationManagement", AdapterType)]
    [InlineData("DashboardManagement", DashboardType)]
    [InlineData("BotManagement", BotJobType)]
    public async Task Enforce_WriterRole_Writes(string role, string type)
    {
        await ApplyAsync(Repository(), Session(Caller(role)), Insert(type));

        AssertPersisted(true);
    }

    // Abuse case 2: a role-less client edits the configuration of a running workload (Adapter, Application, AdapterPool);
    // the workload type admits the Client kind, so only the writer role keeps it out.
    [Theory]
    [InlineData(AdapterType)]
    [InlineData(ApplicationType)]
    [InlineData(AdapterPoolType)]
    public async Task Enforce_RoleLessClientChangingAWorkload_IsRefused_ThoughItsKindIsAdmitted(string type)
    {
        var ex = await Assert.ThrowsAsync<RuntimeRepositoryException>(() =>
            ApplyAsync(Repository(), Session(Caller()), Update(type)));

        Assert178(ex, type);
        AssertPersisted(false);
    }

    [Fact]
    public async Task Enforce_ChannelWriteOfAWriteAccessType_StillPasses()
    {
        await ApplyAsync(Repository(), Session(Caller().WithWriteChannel(AgentHostChannel)), Insert(AgentHostType));

        AssertPersisted(true);
    }

    [Fact]
    public async Task SystemSession_KeepsItsBypass()
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(RtSecurityContext.System);

        await ApplyAsync(Repository(), session, Insert(AdapterType));

        AssertPersisted(true);
    }

    [Fact]
    public async Task AuditOnly_LetsTheWritePass_AndPublishesWhoWroteWhatThroughWhichPath()
    {
        await ApplyAsync(Repository(RtDefaultWriteMode.AuditOnly), Session(Caller("Reader")), Insert(DashboardType));

        AssertPersisted(true);
        var auditEvent = Assert.Single(_events);
        Assert.Equal(DataPermissionAudit.DefaultWriteViolationCategory, auditEvent.Category);
        Assert.Equal("caller-1", auditEvent.Metadata!["SubjectId"]);
        Assert.Equal("Client", auditEvent.Metadata["PrincipalKind"]);
        Assert.Equal("Reader", auditEvent.Metadata["Roles"]);
        Assert.Equal(DashboardType, auditEvent.Metadata["CkTypeId"]);
        Assert.Equal("create", auditEvent.Metadata["Action"]);
        Assert.Equal("write funnel", auditEvent.Metadata["Path"]);
        Assert.DoesNotContain("Bearer", auditEvent.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AuditOnly_WriterRole_PublishesNothing()
    {
        await ApplyAsync(Repository(RtDefaultWriteMode.AuditOnly), Session(Caller("TenantManagement")),
            Insert(DashboardType));

        Assert.Empty(_events);
    }

    [Fact]
    public async Task Off_LetsEverythingPass_AndPublishesNothing()
    {
        await ApplyAsync(Repository(RtDefaultWriteMode.Off), Session(Caller()), Insert(AdapterType));

        AssertPersisted(true);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task UnconfiguredResolver_RunsTheRuleInAuditOnly_NeverOff()
    {
        await ApplyAsync(Repository(mode: null), Session(Caller()), Insert(AdapterType));

        AssertPersisted(true);
        Assert.Single(_events);
    }
}
