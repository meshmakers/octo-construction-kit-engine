using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     The default writer rule at the engine: a principal without a role that may write a type no enforced data policy
///     and no <c>writeAccess</c> governs cannot create, update, delete or change an association of its entities. One test
///     per abuse case (role-less client, client with an unrelated role, every operation), the writer sets per model, and
///     the regressions: <c>writeAccess</c> types (channel writes), enforced data policies, AuditOnly policy grants, system
///     sessions and the Off mode keep their behaviour.
/// </summary>
public class DefaultWriteGuardTests
{
    private const string Tenant = "tenant1";

    private static readonly RtDefaultWritePolicy Enforce = new(RtDefaultWriteMode.Enforce,
        RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel);

    private static ICkCacheService Cache()
    {
        var cache = A.Fake<ICkCacheService>();
        Register(cache, Tenant);
        return cache;
    }

    private static IReadOnlyList<DefaultWriteViolation> Find(RtSecurityContext caller, params TypeWriteTarget[] targets) =>
        DefaultWriteGuard.Find(Cache(), Tenant, caller, PolicyTable(), Enforce, targets);

    private static TypeWriteTarget Create(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationCreate, ExactType: true);

    private static TypeWriteTarget Update(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationUpdate);

    private static TypeWriteTarget Delete(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationDelete);

    private static TypeWriteTarget Associate(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationAssociation);

    public static TheoryData<string, string> AbuseCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in OpenConfigurationTypes)
        {
            foreach (var operation in new[]
                     {
                         TypeWriteAccessGuard.OperationCreate, TypeWriteAccessGuard.OperationUpdate,
                         TypeWriteAccessGuard.OperationReplace, TypeWriteAccessGuard.OperationDelete,
                         TypeWriteAccessGuard.OperationAssociation
                     })
            {
                data.Add(type, operation);
            }
        }

        return data;
    }

    private static TypeWriteTarget Target(string type, string operation) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), operation, ExactType: operation == TypeWriteAccessGuard.OperationCreate);

    // Abuse cases 2, 3, 4, 6: a role-less client writes or deletes communication, UI, bot, notification and AI
    // configuration entities.
    [Theory]
    [MemberData(nameof(AbuseCases))]
    public void RoleLessClient_IsRefused_OnEveryOperation(string type, string operation)
    {
        var violation = Assert.Single(Find(Caller(), Target(type, operation)));

        Assert.Equal(type, violation.CkTypeId.SemanticVersionedFullName);
        Assert.Contains("TenantManagement", violation.WriterRoles);
    }

    // Abuse case 5: a client with an unrelated role (a read role, a file role, a role of another domain).
    [Theory]
    [MemberData(nameof(AbuseCases))]
    public void ClientWithUnrelatedRoles_IsRefused_OnEveryOperation(string type, string operation)
    {
        Assert.Single(Find(Caller("FileViewer", "FileManagement", HrRole, "Reader"), Target(type, operation)));
    }

    [Theory]
    [InlineData("TenantManagement")]
    [InlineData("Development")]
    [InlineData("DataModelManagement")]
    [InlineData("CommunicationManagement")]
    public void DefaultWriterRoles_WriteEveryOpenType(string role)
    {
        var targets = OpenConfigurationTypes.SelectMany(t => new[] { Create(t), Update(t), Delete(t), Associate(t) })
            .ToArray();

        Assert.Empty(Find(Caller(role), targets));
    }

    [Theory]
    [InlineData("DashboardManagement", DashboardType, true)]
    [InlineData("DashboardManagement", AdapterType, false)]
    [InlineData("BotManagement", BotJobType, true)]
    [InlineData("BotManagement", DashboardType, false)]
    [InlineData("ReportingManagement", DashboardType, false)]
    public void ModelRoles_WriteOnlyTheirModel(string role, string type, bool allowed)
    {
        Assert.Equal(allowed, Find(Caller(role), Create(type)).Count == 0);
    }

    [Fact]
    public void DerivedTypeOfAnotherModel_InheritsTheWriterSetOfItsBaseModel()
    {
        Assert.Empty(Find(Caller("DashboardManagement"), Create(SpecialWidgetType)));
        Assert.Single(Find(Caller("BotManagement"), Create(SpecialWidgetType)));
    }

    [Fact]
    public void UpdateNamingABaseType_IsJudgedForItsDerivedTypes_CreateOnlyForTheExactType()
    {
        // The writer set of System.UI covers the derived Custom type, so the derived type adds nothing here; a role
        // outside both refuses the base itself.
        Assert.Empty(Find(Caller("DashboardManagement"), Update(WidgetType)));
        var violation = Assert.Single(Find(Caller(), Update(WidgetType)));
        Assert.Equal(WidgetType, violation.CkTypeId.SemanticVersionedFullName);
    }

    // AC "existing rules unchanged": a write on a channel that every writeAccess block lists needs no role.
    [Fact]
    public void ChannelWrite_OfAWriteAccessType_NeedsNoRole()
    {
        Assert.Empty(Find(Caller().WithWriteChannel(AgentHostChannel), Create(AgentHostType), Update(AgentHostType),
            Delete(AgentHostType)));
        Assert.Empty(Find(Caller().WithWriteChannel(AgentQualityChannel), Create(AgentEvalResultType)));
    }

    // Abuse case 2: the workload types admit the principal kinds Interactive and Client; a role-less client (or one with
    // an unrelated role) is admitted by its kind but holds no writer role, so it cannot change an adapter's or
    // application's configuration (chart, values, image, pipeline).
    public static TheoryData<string, string> WorkloadAbuseCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in WorkloadTypes)
        {
            foreach (var operation in new[]
                     {
                         TypeWriteAccessGuard.OperationCreate, TypeWriteAccessGuard.OperationUpdate,
                         TypeWriteAccessGuard.OperationReplace, TypeWriteAccessGuard.OperationDelete,
                         TypeWriteAccessGuard.OperationAssociation
                     })
            {
                data.Add(type, operation);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(WorkloadAbuseCases))]
    public void Workload_KindAdmittedRoleLessClient_IsRefused(string type, string operation)
    {
        Assert.Single(Find(Caller(), Target(type, operation)));
        Assert.Single(Find(Caller("FileViewer", "DashboardManagement"), Target(type, operation)));
        Assert.Empty(Find(Caller("CommunicationManagement"), Target(type, operation)));
    }

    // Abuse case 2/4 for the System.Ai types whose writeAccess admits a principal kind: the kind is not a role.
    [Theory]
    [InlineData(AgentEvalResultType)]
    [InlineData(AiAgentConfigType)]
    [InlineData(AiQuotaLimitType)]
    public void AiType_KindAdmittedWithoutRole_IsRefused_ChannelOrWriterRolePasses(string type)
    {
        Assert.Single(Find(Caller(), Create(type)));
        Assert.Single(Find(RtSecurityContext.ForUser("person-1", ["Reader"], RtPrincipalKind.Interactive),
            Update(type)));
        Assert.Empty(Find(Caller("TenantManagement"), Create(type)));
    }

    [Fact]
    public void ChannelThatNotEveryBlockLists_DoesNotExemptFromTheRole()
    {
        // AgentHostTools is listed on AgentHost only; on AgentEvalResult the client is admitted by its kind.
        Assert.Single(Find(Caller().WithWriteChannel(AgentHostChannel), Create(AgentEvalResultType)));
    }

    // AC "existing rules unchanged": an enforced data policy decides on its own (the data-permission guard), also for a
    // role outside the default writer set and for a role-less caller (that guard refuses it, not this rule).
    [Fact]
    public void TypeWithEnforcedDataPolicy_IsLeftToThePolicy()
    {
        Assert.Empty(Find(Caller(HrRole), Create(EmployeeType), Delete(EmployeeType)));
        Assert.Empty(Find(Caller(), Create(EmployeeType)));
    }

    [Fact]
    public void AuditOnlyPolicyGrant_AdmitsItsRoles_OthersNeedTheWriterSet()
    {
        Assert.Empty(Find(Caller(NoteRole), Create(NoteType)));
        Assert.Single(Find(Caller(), Create(NoteType)));
        Assert.Empty(Find(Caller("TenantManagement"), Create(NoteType)));
    }

    [Fact]
    public void SystemSession_IsNeverJudged()
    {
        Assert.Empty(DefaultWriteGuard.Find(Cache(), Tenant, RtSecurityContext.System, PolicyTable(), Enforce,
            OpenConfigurationTypes.Select(Create)));
    }

    [Fact]
    public void ModeOff_JudgesNothing()
    {
        var off = new RtDefaultWritePolicy(RtDefaultWriteMode.Off, RtDefaultWritePolicy.DefaultRoles);

        Assert.Empty(DefaultWriteGuard.Find(Cache(), Tenant, Caller(), PolicyTable(), off,
            OpenConfigurationTypes.Select(Create)));
    }

    [Fact]
    public void UnknownType_IsLeftToTheWritePath()
    {
        Assert.Empty(Find(Caller(), Create("Unknown/Thing")));
    }

    [Fact]
    public void RefusalMessage_Is178_AndNamesTypeWriterRolesAndCallerRoles_NeverATokenValue()
    {
        var violation = Assert.Single(Find(Caller("Reader"), Create(DashboardType)));
        var message = DefaultWriteGuard.ToMessage(violation, RtPrincipalKind.Client, ["Reader"]);

        Assert.Equal(178, message.MessageNumber);
        Assert.Equal(DashboardType, message.Parameters["ckTypeId"]);
        Assert.Equal(TypeWriteAccessGuard.OperationCreate, message.Parameters["operation"]);
        Assert.Contains("DashboardManagement", message.Parameters["writerRoles"]);
        Assert.Contains("TenantManagement", message.Parameters["writerRoles"]);
        Assert.Equal("Client", message.Parameters["principalKind"]);
        Assert.Equal("Reader", message.Parameters["roles"]);
    }

    [Fact]
    public void Options_DefaultToAuditOnlyWithTheDefaultSets_AndConfiguredListsReplaceThem()
    {
        var defaults = new RtDefaultWriteOptions().ToPolicy();
        Assert.Equal(RtDefaultWriteMode.AuditOnly, defaults.Mode);
        Assert.Equal(RtDefaultWritePolicy.DefaultRoles.Order(), defaults.Roles.Order());
        Assert.True(defaults.Admits(["System.Reporting"], ["ReportingManagement"]));

        var configured = new RtDefaultWriteOptions
        {
            Mode = RtDefaultWriteMode.Enforce,
            Roles = ["TenantManagement"],
            RolesByModel = new Dictionary<string, string[]> { ["System.UI"] = ["UiEditors"] }
        }.ToPolicy();
        Assert.Equal(RtDefaultWriteMode.Enforce, configured.Mode);
        Assert.False(configured.Admits(["System.Communication"], ["CommunicationManagement"]));
        Assert.True(configured.Admits(["System.UI"], ["UiEditors"]));
        Assert.False(configured.Admits(["System.UI"], ["DashboardManagement"]));
    }

    [Fact]
    public void HostConfiguration_ReachesTheResolversRule_DefaultIsAuditOnly()
    {
        static IDataPermissionResolver Resolver(Dictionary<string, string?> settings)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
            services.AddSingleton(A.Fake<ICkCacheService>());
            services.AddRuntimeEngine();
            return services.BuildServiceProvider().GetRequiredService<IDataPermissionResolver>();
        }

        Assert.Equal(RtDefaultWriteMode.AuditOnly, Resolver([]).DefaultWritePolicy!.Mode);

        var enforced = Resolver(new Dictionary<string, string?>
        {
            ["DataPermissions:DefaultWriters:Mode"] = "Enforce",
            ["DataPermissions:DefaultWriters:RolesByModel:System.UI:0"] = "UiEditors"
        }).DefaultWritePolicy!;
        Assert.Equal(RtDefaultWriteMode.Enforce, enforced.Mode);
        Assert.True(enforced.Admits(["System.UI"], ["UiEditors"]));
        Assert.True(enforced.Admits(["System.Communication"], ["CommunicationManagement"]));
    }

    [Fact]
    public async Task AuditOnlyReport_WithAnAuditSink_StillLogsTheSurveyLine()
    {
        // AB#10093 lane check: the asset repository has an audit sink, whose event store fails in a tenant without the
        // System.Notification event type; the log line must not depend on the sink.
        var sink = A.Fake<IAuditEventSink>();
        var logger = new CapturingLogger();
        var violation = new DefaultWriteViolation(Create(DashboardType), Rt(DashboardType), ["DashboardManagement"],
            RtDefaultWriteMode.AuditOnly);
        var result = new OperationResult();

        await DefaultWriteGuard.ReportAsync([violation], Tenant,
            RtSecurityContext.ForUser("client-x", [], RtPrincipalKind.Client) with { ClientId = "client-x" },
            "write funnel", sink, logger, result);

        Assert.False(result.HasErrors);

        A.CallTo(() => sink.PublishAsync(A<AuditEvent>._, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Contains("client-x", entry.Message);
        Assert.Contains(DashboardType, entry.Message);
        Assert.Contains("roles: none", entry.Message);
        Assert.Contains(Tenant, entry.Message);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
    }
}
