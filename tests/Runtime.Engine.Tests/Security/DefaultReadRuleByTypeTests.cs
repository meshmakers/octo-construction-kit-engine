using FakeItEasy;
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
///     AB#11295: the per-type entry of the default reader rule (<c>RolesByType</c>). The knowledge lint service account
///     (role <c>KnowledgeLinter</c>) reads exactly KnowledgePage and KnowledgePageVersion and nothing else; the readers of
///     the two types before the change keep reading them; a per-type entry never widens a replacement set or a type
///     derived from the listed type. One test per abuse case of the story.
/// </summary>
public class DefaultReadRuleByTypeTests
{
    private const string Tenant = "tenant1";
    private const string OtherTenant = "tenant2";
    private const string KnowledgePageType = "System.Ai/KnowledgePage";
    private const string KnowledgePageVersionType = "System.Ai/KnowledgePageVersion";
    private const string DerivedKnowledgePageType = "Custom/TeamKnowledgePage";
    private const string SessionCommandType = "System.Ai/SessionCommand";
    private const string UserType = "System.Identity/User";
    private const string LinterRole = "KnowledgeLinter";

    private static readonly RtDefaultReadPolicy Enforce = new(RtDefaultReadMode.Enforce,
        RtDefaultReadPolicy.DefaultRoles, RtDefaultReadPolicy.DefaultRolesByModel,
        RtDefaultReadPolicy.DefaultReplacementRolesByModel, RtDefaultReadPolicy.DefaultRolesByType);

    /// <summary>The types the linter must not read: other System.Ai types, a domain type, configuration types.</summary>
    private static readonly string[] OtherTypes =
        [AgentHostType, SessionCommandType, AiConfigurationType, NoteType, EmployeeType, DashboardType, BotJobType,
            DerivedKnowledgePageType, UserType];

    private static ICkCacheService Cache(string tenantId = Tenant)
    {
        var cache = A.Fake<ICkCacheService>();
        Register(cache, tenantId);
        var extra = new List<CkTypeGraph>
        {
            Graph(KnowledgePageType, null, null, DerivedKnowledgePageType),
            Graph(DerivedKnowledgePageType, null, KnowledgePageType),
            Graph(KnowledgePageVersionType),
            Graph(SessionCommandType),
            Graph(UserType)
        };
        foreach (var graph in extra)
        {
            var rtId = graph.CkTypeId.ToRtCkId();
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => cache.GetRtCkType(tenantId, rtId)).Returns(graph);
            A.CallTo(() => cache.TryGetRtCkType(tenantId, rtId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
            A.CallTo(() => cache.TryGetCkType(tenantId, graph.CkTypeId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        var all = cache.GetCkTypes(tenantId).Concat(extra).ToList();
        A.CallTo(() => cache.GetCkTypes(tenantId)).Returns(all);
        return cache;
    }

    private sealed class Resolver(RtDefaultReadPolicy? readPolicy) : IDataPermissionResolver
    {
        public Task<RtDataPolicyTable> GetPolicyTableAsync(IRuntimeRepository runtimeRepository) =>
            Task.FromResult(RtDataPolicyTable.Empty);

        public void Invalidate(string tenantId)
        {
        }

        public RtDefaultReadPolicy? DefaultReadPolicy => readPolicy;
    }

    private static Task<RtDataSecurityQueryFilter?> CreateAsync(RtSecurityContext caller,
        RtDefaultReadPolicy? policy = null, IOptions<RtDefaultReadOptions>? options = null, string tenantId = Tenant)
    {
        var repository = A.Fake<IRuntimeRepository>();
        A.CallTo(() => repository.TenantId).Returns(tenantId);
        var factory = new DataSecurityFilterFactory(new Resolver(options == null ? policy ?? Enforce : policy),
            Cache(tenantId), options);
        return factory.CreateAsync(repository, caller);
    }

    // AC2: in Enforce the linter reads every row of the two knowledge types.
    [Fact]
    public async Task Enforce_Linter_ReadsBothKnowledgeTypes()
    {
        var filter = await CreateAsync(Caller(LinterRole, "StreamDataReader"));

        Assert.NotNull(filter);
        Assert.True(filter.DefaultDeny);
        Assert.True(filter.IsFullyReadable(KnowledgePageType));
        Assert.True(filter.IsFullyReadable(KnowledgePageVersionType));
    }

    // Abuse case 1: the linter reads another open type (System.Ai/AgentHost, SessionCommand, a domain type) - 0 rows.
    [Fact]
    public async Task Enforce_Linter_ReadsNoOtherType()
    {
        var filter = await CreateAsync(Caller(LinterRole, "StreamDataReader"));

        Assert.NotNull(filter);
        Assert.All(OtherTypes, t => Assert.True(filter.IsAlwaysDenied(t), t));
    }

    // Abuse case: a type derived from a listed type in another model is not admitted by the entry.
    [Fact]
    public async Task Enforce_Linter_DoesNotReadATypeDerivedFromAListedType()
    {
        var filter = await CreateAsync(Caller(LinterRole));

        Assert.NotNull(filter);
        Assert.True(filter.IsAlwaysDenied(DerivedKnowledgePageType));
    }

    // Engine-side scope of abuse case 2: the admission follows the role, not the principal - a principal without the
    // role (a user or another client with the baseline role only) reads neither type. A user or client that holds the
    // role is admitted by design; that the role is assigned only to knowledge-linter is tested in octo-ai-services
    // (System.Ai.Knowledge seed).
    [Theory]
    [InlineData("StreamDataReader")]
    [InlineData("AgentSessionReporter")]
    public async Task Enforce_PrincipalWithoutTheRole_ReadsNoKnowledgePage(string role)
    {
        var filter = await CreateAsync(Caller(role));

        Assert.NotNull(filter);
        Assert.True(filter.IsAlwaysDenied(KnowledgePageType));
        Assert.True(filter.IsAlwaysDenied(KnowledgePageVersionType));
    }

    // Engine-side scope only, not abuse case 3: the read filter does not depend on the tenant, so this test cannot show
    // a cross-tenant read. It shows that the per-type scope is the same two types in any tenant and nothing more.
    // Tenant isolation (tenant A's linter cannot reach tenant B) is the token's tenant binding in identity and the
    // repository of the caller's tenant, not this rule.
    [Fact]
    public async Task Enforce_Linter_InAnotherTenant_GetsOnlyTheSameTwoTypes()
    {
        var filter = await CreateAsync(Caller(LinterRole), tenantId: OtherTenant);

        Assert.NotNull(filter);
        Assert.True(filter.IsFullyReadable(KnowledgePageType));
        Assert.All(OtherTypes, t => Assert.True(filter.IsAlwaysDenied(t), t));
    }

    // Abuse case 4 / AC3: the readers of the two types before the change read them unchanged, in Enforce and AuditOnly.
    [Theory]
    [InlineData("TenantReader")]
    [InlineData("Development")]
    [InlineData("DataModelManagement")]
    [InlineData("CommunicationManagement")]
    public async Task ReadersBeforeTheChange_StillReadTheKnowledgeTypes(string role)
    {
        var enforce = await CreateAsync(Caller(role));
        Assert.NotNull(enforce);
        Assert.False(enforce.DefaultDeny);
        Assert.True(enforce.IsFullyReadable(KnowledgePageType));
        Assert.True(enforce.IsFullyReadable(KnowledgePageVersionType));

        var auditOnly = await CreateAsync(Caller(role), RtDefaultReadPolicy.Default);
        Assert.True(auditOnly == null || auditOnly.IsFullyReadable(KnowledgePageType));
        Assert.True(auditOnly == null || auditOnly.DefaultReadAudit?.Denies(KnowledgePageType) != true);
    }

    // AuditOnly: the linter's knowledge reads are no would-deny reads any more (AC6 survey), other types still are.
    [Fact]
    public async Task AuditOnly_Linter_IsNoWouldDenyReaderOfTheKnowledgeTypes()
    {
        var filter = await CreateAsync(Caller(LinterRole), RtDefaultReadPolicy.Default);

        Assert.NotNull(filter);
        Assert.False(filter.HasEnforcement);
        Assert.NotNull(filter.DefaultReadAudit);
        Assert.False(filter.DefaultReadAudit.Denies(KnowledgePageType));
        Assert.False(filter.DefaultReadAudit.Denies(KnowledgePageVersionType));
        Assert.True(filter.DefaultReadAudit.Denies(AgentHostType));
    }

    // A per-type entry on a type with a replacement set (System.Identity) admits nothing.
    [Fact]
    public async Task PerTypeEntry_NeverWidensAReplacementSet()
    {
        var options = Options.Create(new RtDefaultReadOptions
        {
            Mode = RtDefaultReadMode.Enforce,
            RolesByType = new Dictionary<string, string[]> { [UserType] = [LinterRole] }
        });

        var filter = await CreateAsync(Caller(LinterRole), options: options);

        Assert.NotNull(filter);
        Assert.True(filter.IsAlwaysDenied(UserType));
        Assert.True(filter.IsFullyReadable(KnowledgePageType));
    }

    [Fact]
    public void Default_AdmitsTheLinterForExactlyTheTwoKnowledgeTypes()
    {
        var policy = new RtDefaultReadOptions().ToPolicy();

        Assert.Equal([KnowledgePageType, KnowledgePageVersionType],
            policy.RolesByType.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.True(policy.AdmitsType(KnowledgePageType, [LinterRole]));
        Assert.True(policy.AdmitsType("System.Ai@4.13.0/KnowledgePageVersion", [LinterRole]));
        Assert.True(policy.AdmitsType("System.Ai/KnowledgePage-1", [LinterRole]));
        Assert.False(policy.AdmitsType(AgentHostType, [LinterRole]));
        Assert.False(policy.AdmitsType(KnowledgePageType, ["StreamDataReader"]));
        Assert.Equal(RtDefaultReadPolicy.DefaultRolesByType.Keys, RtDefaultReadPolicy.Default.RolesByType.Keys);
    }

    [Fact]
    public void Options_MergeRolesByType_OntoTheDefault()
    {
        var policy = new RtDefaultReadOptions
        {
            RolesByType = new Dictionary<string, string[]>
            {
                ["Basic@2/Note"] = ["NoteLinter"],
                // The environment variable spelling of a default key replaces the default entry.
                ["System.Ai_KnowledgePageVersion"] = []
            }
        }.ToPolicy();

        Assert.True(policy.AdmitsType(KnowledgePageType, [LinterRole]));
        Assert.False(policy.AdmitsType(KnowledgePageVersionType, [LinterRole]));
        Assert.True(policy.AdmitsType(NoteType, ["NoteLinter"]));
    }

    [Fact]
    public void InvalidKey_IsRefusedAtStart()
    {
        var options = new RtDefaultReadOptions
        {
            RolesByType = new Dictionary<string, string[]> { ["KnowledgePage"] = [LinterRole] }
        };

        Assert.Throws<ArgumentException>(() => options.ToPolicy());
    }

    [Fact]
    public void HostConfiguration_BindsRolesByType()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataPermissions:DefaultReaders:Mode"] = "Enforce",
            ["DataPermissions:DefaultReaders:RolesByType:Basic/Note:0"] = "NoteLinter"
        }).Build();
        var options = configuration.GetSection(RtDefaultReadOptions.SectionName).Get<RtDefaultReadOptions>();

        Assert.NotNull(options);
        var policy = options.ToPolicy();
        Assert.True(policy.AdmitsType(NoteType, ["NoteLinter"]));
        Assert.True(policy.AdmitsType(KnowledgePageType, [LinterRole]));
    }
}
