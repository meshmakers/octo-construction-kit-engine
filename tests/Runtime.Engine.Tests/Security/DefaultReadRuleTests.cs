using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     AB#10501 / AB#11221: the default reader rule as the read filter factory builds it. One test per abuse case
///     (role-less client, client with an unrelated role, a domain role on System.Identity, an AuditOnly grant on
///     System.Identity) and the admissions (broad reader set, model roles incl. a derived type in another model, an
///     AuditOnly grant, an enforced policy deciding alone, system sessions), the modes and the configuration. The rows
///     themselves are judged in MongoDB by their stored type (engine-mongodb DefaultReaderRuleTests).
/// </summary>
public class DefaultReadRuleTests
{
    private const string Tenant = "tenant1";
    private const string UserType = "System.Identity/User";
    private const string ClientType = "System.Identity/Client";
    private const string CustomUserType = "Custom/ExternalUser";

    private static readonly RtDefaultReadPolicy Enforce = new(RtDefaultReadMode.Enforce,
        RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
        RtDefaultReadPolicy.DefaultReplacementRolesByModel);

    private static readonly RtDefaultReadPolicy AuditOnly = RtDefaultReadPolicy.Default;

    private static ICkCacheService Cache()
    {
        var cache = A.Fake<ICkCacheService>();
        Register(cache, Tenant);
        var extra = new List<CkTypeGraph>
        {
            Graph(UserType, null, null, CustomUserType),
            Graph(CustomUserType, null, UserType),
            Graph(ClientType)
        };
        foreach (var graph in extra)
        {
            var rtId = graph.CkTypeId.ToRtCkId();
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => cache.GetRtCkType(Tenant, rtId)).Returns(graph);
            A.CallTo(() => cache.TryGetRtCkType(Tenant, rtId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
            A.CallTo(() => cache.TryGetCkType(Tenant, graph.CkTypeId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        var all = cache.GetCkTypes(Tenant).Concat(extra).ToList();
        A.CallTo(() => cache.GetCkTypes(Tenant)).Returns(all);
        return cache;
    }

    private sealed class Resolver(RtDataPolicyTable table, RtDefaultReadPolicy? readPolicy) : IDataPermissionResolver
    {
        public Task<RtDataPolicyTable> GetPolicyTableAsync(IRuntimeRepository runtimeRepository) =>
            Task.FromResult(table);

        public void Invalidate(string tenantId)
        {
        }

        public RtDefaultReadPolicy? DefaultReadPolicy => readPolicy;
    }

    private static Task<RtDataSecurityQueryFilter?> CreateAsync(RtSecurityContext caller,
        RtDefaultReadPolicy? policy = null, RtDataPolicyTable? table = null,
        IOptions<RtDefaultReadOptions>? options = null)
    {
        var repository = A.Fake<IRuntimeRepository>();
        A.CallTo(() => repository.TenantId).Returns(Tenant);
        var factory = new DataSecurityFilterFactory(
            new Resolver(table ?? RtDataPolicyTable.Empty, options == null ? policy ?? Enforce : policy), Cache(),
            options);
        return factory.CreateAsync(repository, caller);
    }

    private static readonly string[] AllTypes =
        [DashboardType, WidgetType, SpecialWidgetType, BotJobType, NotificationType, AdapterType, UserType, ClientType,
            CustomUserType, NoteType];

    // Abuse case: a role-less client reads no row of any open type, also of a type unknown to the CK cache.
    [Fact]
    public async Task Enforce_RolelessClient_IsDeniedEveryType()
    {
        var filter = await CreateAsync(Caller());

        Assert.NotNull(filter);
        Assert.True(filter.DefaultDeny);
        Assert.True(filter.HasEnforcement);
        Assert.All(AllTypes, t => Assert.True(filter.IsAlwaysDenied(t), t));
        Assert.True(filter.IsAlwaysDenied("Unknown/StoredType"));
    }

    // Abuse case: a client with an unrelated role (the agent host's session reporter role, a file role).
    [Theory]
    [InlineData("AgentSessionReporter")]
    [InlineData("FilesReader")]
    [InlineData("HrManagement")]
    public async Task Enforce_UnrelatedRole_IsDeniedEveryOpenType(string role)
    {
        var filter = await CreateAsync(Caller(role));

        Assert.NotNull(filter);
        Assert.True(filter.DefaultDeny);
        Assert.All(AllTypes, t => Assert.True(filter.IsAlwaysDenied(t), t));
    }

    [Theory]
    [InlineData("TenantManagement")]
    [InlineData("Development")]
    [InlineData("DataModelManagement")]
    [InlineData("CommunicationManagement")]
    [InlineData("TenantReader")]
    public async Task Enforce_BroadReaderRole_ReadsEveryOpenType_ButIdentityOnlyWithItsSet(string role)
    {
        var filter = await CreateAsync(Caller(role));

        var identityReadable = role == "TenantManagement";
        if (identityReadable)
        {
            // TenantManagement is in the broad set and in the System.Identity set: nothing to filter (dormant).
            Assert.Null(filter);
            return;
        }

        Assert.NotNull(filter);
        Assert.False(filter.DefaultDeny);
        foreach (var type in new[] { DashboardType, SpecialWidgetType, BotJobType, NotificationType, AdapterType })
        {
            Assert.True(filter.IsFullyReadable(type), type);
        }

        Assert.True(filter.IsAlwaysDenied(UserType));
        Assert.True(filter.IsAlwaysDenied(ClientType));
        // A type derived from a System.Identity type in another model keeps the replacement set.
        Assert.True(filter.IsAlwaysDenied(CustomUserType));
    }

    [Fact]
    public async Task Enforce_UserManagement_ReadsOnlyIdentity()
    {
        var filter = await CreateAsync(Caller("UserManagement"));

        Assert.NotNull(filter);
        Assert.True(filter.DefaultDeny);
        Assert.True(filter.IsFullyReadable(UserType));
        Assert.True(filter.IsFullyReadable(CustomUserType));
        Assert.True(filter.IsAlwaysDenied(DashboardType));
    }

    [Theory]
    [InlineData("DashboardViewer")]
    [InlineData("DashboardManagement")]
    public async Task Enforce_ModelRole_ReadsTheModelAndItsDerivedTypesOnly(string role)
    {
        var filter = await CreateAsync(Caller(role));

        Assert.NotNull(filter);
        Assert.True(filter.IsFullyReadable(DashboardType));
        Assert.True(filter.IsFullyReadable(WidgetType));
        // Custom/SpecialWidget derives from System.UI/Widget: the System.UI roles read it as well.
        Assert.True(filter.IsFullyReadable(SpecialWidgetType));
        Assert.True(filter.IsAlwaysDenied(BotJobType));
        Assert.True(filter.IsAlwaysDenied(UserType));
    }

    [Fact]
    public async Task Enforce_AuditOnlyPolicyGrant_AdmitsTheType_ButNotIdentity()
    {
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("bot.audit", [BotJobType], [RtDataAction.Read], OwnedOnly: false, AuditOnly: true,
                GrantedRoleNames: ["JobViewer"]),
            new RtDataPolicyRule("identity.audit", [UserType], [RtDataAction.Read], OwnedOnly: false, AuditOnly: true,
                GrantedRoleNames: ["JobViewer"])
        ]);

        var filter = await CreateAsync(Caller("JobViewer"), table: table);

        Assert.NotNull(filter);
        Assert.True(filter.IsFullyReadable(BotJobType));
        Assert.True(filter.IsAlwaysDenied(DashboardType));
        // AC3: System.Identity stays with its replacement set while its policy is AuditOnly.
        Assert.True(filter.IsAlwaysDenied(UserType));
    }

    [Fact]
    public async Task Enforce_EnforcedPolicy_DecidesAlone()
    {
        // Basic/Employee is governed by an enforced policy granting HrManagement.
        var hr = await CreateAsync(Caller(HrRole), table: PolicyTable());
        Assert.NotNull(hr);
        Assert.True(hr.IsFullyReadable(EmployeeType));
        Assert.True(hr.IsAlwaysDenied(DashboardType));

        var reader = await CreateAsync(Caller("TenantReader"), table: PolicyTable());
        Assert.NotNull(reader);
        Assert.True(reader.IsAlwaysDenied(EmployeeType));
        Assert.True(reader.IsFullyReadable(DashboardType));
    }

    [Fact]
    public async Task SystemSession_IsNotJudged()
    {
        Assert.Null(await CreateAsync(RtSecurityContext.System));
    }

    [Fact]
    public async Task AuditOnly_FiltersNothing_AndNamesTheWouldDenyTypes()
    {
        var filter = await CreateAsync(Caller(), AuditOnly);

        Assert.NotNull(filter);
        Assert.False(filter.HasEnforcement);
        Assert.False(filter.DefaultDeny);
        Assert.Equal(string.Empty, filter.ComputeCacheSegment());
        Assert.NotNull(filter.DefaultReadAudit);
        Assert.True(filter.DefaultReadAudit.Denies(DashboardType));
        Assert.True(filter.IsFullyReadable(DashboardType));
    }

    [Fact]
    public async Task AuditOnly_ReaderRole_GetsNoFilterInATenantWithoutPolicies()
    {
        // TenantManagement reads every type including System.Identity: the dormant guarantee holds.
        Assert.Null(await CreateAsync(Caller("TenantManagement"), AuditOnly));
        Assert.Null(await CreateAsync(Caller("TenantManagement"), Enforce));
    }

    [Fact]
    public async Task Off_GetsNoFilterInATenantWithoutPolicies()
    {
        Assert.Null(await CreateAsync(Caller(), RtDefaultReadPolicy.Off));
    }

    [Fact]
    public async Task CacheSegment_CarriesTheDecision()
    {
        var denied = await CreateAsync(Caller());
        var reader = await CreateAsync(Caller("TenantReader"));
        Assert.NotNull(denied);
        Assert.NotNull(reader);
        Assert.NotEqual(denied.ComputeCacheSegment(), reader.ComputeCacheSegment());

        var withoutDecision = denied with { DefaultDeny = false };
        Assert.NotEqual(denied.ComputeCacheSegment(), withoutDecision.ComputeCacheSegment());
    }

    private static (DataSecurityFilterFactory Factory, IRuntimeRepository Repository) SharedFactory(
        RtDataPolicyTable? table = null)
    {
        var repository = A.Fake<IRuntimeRepository>();
        A.CallTo(() => repository.TenantId).Returns(Tenant);
        return (new DataSecurityFilterFactory(new Resolver(table ?? RtDataPolicyTable.Empty, Enforce), Cache()),
            repository);
    }

    // Abuse case: the read scope is cached in the (singleton) factory; a reader's scope must never reach a
    // role-less caller that comes through the same factory afterwards, and the other way round.
    [Fact]
    public async Task ScopeCache_KeepsPrincipalsApart()
    {
        var (factory, repository) = SharedFactory();

        var reader = await factory.CreateAsync(repository, Caller("DashboardViewer"));
        var roleless = await factory.CreateAsync(repository, Caller());
        var readerAgain = await factory.CreateAsync(repository, Caller("DashboardViewer"));

        Assert.NotNull(reader);
        Assert.NotNull(roleless);
        Assert.NotNull(readerAgain);
        Assert.True(reader.IsFullyReadable(DashboardType));
        Assert.True(roleless.IsAlwaysDenied(DashboardType));
        Assert.True(readerAgain.IsFullyReadable(DashboardType));
        Assert.NotEqual(reader.ComputeCacheSegment(), roleless.ComputeCacheSegment());
    }

    // Abuse case: an AuditOnly owned-only grant admits a caller with a subject; a caller with the same roles but
    // without a subject must not reuse that cached scope.
    [Fact]
    public async Task ScopeCache_SeparatesCallersWithAndWithoutSubject()
    {
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("bot.owned", [BotJobType], [RtDataAction.Read], OwnedOnly: true, AuditOnly: true,
                GrantedRoleNames: ["JobViewer"])
        ]);
        var (factory, repository) = SharedFactory(table);

        var withSubject = await factory.CreateAsync(repository, Caller("JobViewer"));
        var withoutSubject = await factory.CreateAsync(repository,
            new RtSecurityContext { SubjectId = null, Roles = ["JobViewer"] });

        Assert.NotNull(withSubject);
        Assert.NotNull(withoutSubject);
        Assert.False(withSubject.IsAlwaysDenied(BotJobType));
        Assert.True(withoutSubject.IsAlwaysDenied(BotJobType));
    }

    [Fact]
    public async Task ConfiguredMode_AppliesWhenTheResolverSetsNone()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DataPermissions:DefaultReaders:Mode"] = "Enforce"
            }).Build();
        var options = new RtDefaultReadOptions();
        configuration.GetSection(RtDefaultReadOptions.SectionName).Bind(options);

        var filter = await CreateAsync(Caller(), options: Options.Create(options));

        Assert.NotNull(filter);
        Assert.True(filter.DefaultDeny);
    }

    [Fact]
    public void Options_MergeReplacementSets_AndReplaceTheOtherLists()
    {
        var policy = new RtDefaultReadOptions
        {
            Roles = ["Custom"],
            RolesByModel = new Dictionary<string, string[]> { ["Basic"] = ["BasicViewer"] },
            ReplacementRolesByModel = new Dictionary<string, string[]> { ["Secrets@2"] = ["SecretAdmin"] }
        }.ToPolicy();

        Assert.Equal(["Custom"], policy.Roles);
        Assert.False(policy.RolesByModel.ContainsKey("System.UI"));
        Assert.True(policy.ReplacementRolesByModel.ContainsKey("System.Identity"));
        Assert.True(policy.ReplacementRolesByModel.ContainsKey("Secrets"));
        Assert.Equal(RtDefaultReadMode.AuditOnly, policy.Mode);
    }

    [Fact]
    public void UndefinedMode_IsTakenAsEnforce()
    {
        var policy = new RtDefaultReadOptions { Mode = (RtDefaultReadMode)42 }.ToPolicy();

        Assert.Equal(RtDefaultReadMode.Enforce, policy.Mode);
        Assert.Equal(["Mode"], policy.UndefinedModeSettings);
    }

    [Fact]
    public void Default_IsAuditOnly_WithTheReaderSetOfTheDesign()
    {
        var policy = new RtDefaultReadOptions().ToPolicy();

        Assert.Equal(RtDefaultReadMode.AuditOnly, policy.Mode);
        Assert.Equal(
            new[] { "CommunicationManagement", "DataModelManagement", "Development", "TenantManagement", "TenantReader" },
            policy.Roles.OrderBy(r => r, StringComparer.Ordinal));
        Assert.Equal(["TenantManagement", "UserManagement"], policy.ReaderRolesOf(["System.Identity"]));
        Assert.True(policy.Admits(["System.UI"], ["DashboardViewer"]));
        Assert.True(policy.Admits(["System.Reporting"], ["ReportingViewer"]));
        Assert.True(policy.Admits(["System.Bot"], ["BotManagement"]));
        Assert.False(policy.Admits(["System.Identity"], ["Development"]));
        Assert.True(policy.Admits(["System.Identity"], ["UserManagement"]));
    }
}
