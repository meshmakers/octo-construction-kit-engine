using FakeItEasy;

using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Engine.Security;

using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     The read filter and the entries of the document audit trail: an entry names a document a policy may hide, so in a
///     tenant that protects any type no caller reads entries directly, also not one a policy grants the entry type.
/// </summary>
public class DataSecurityFilterFactoryTests
{
    private const string Tenant = "tenant1";
    private const string DocType = "Test/Document";
    private const string AuditEntryType = "System/DocumentAuditEntry";

    private static readonly RtSecurityContext Reader = RtSecurityContext.ForUser("user-r", ["Reader"]);
    private static readonly RtSecurityContext Outsider = RtSecurityContext.ForUser("user-x", ["Other"]);

    private static RtDataPolicyRule Rule(string target, bool ownedOnly = false, bool auditOnly = false) =>
        new("rule", new HashSet<string> { target }, [RtDataAction.Read], ownedOnly, auditOnly,
            new HashSet<string> { "Reader" });

    private static Task<RtDataSecurityQueryFilter?> CreateAsync(RtSecurityContext caller, params RtDataPolicyRule[] rules) =>
        CreateAsync(A.Fake<ICkCacheService>(), caller, rules);

    private static Task<RtDataSecurityQueryFilter?> CreateAsync(ICkCacheService ckCache, RtSecurityContext caller,
        params RtDataPolicyRule[] rules)
    {
        var repository = A.Fake<IRuntimeRepository>();
        A.CallTo(() => repository.TenantId).Returns(Tenant);
        var resolver = A.Fake<IDataPermissionResolver>();
        A.CallTo(() => resolver.GetPolicyTableAsync(repository)).Returns(Task.FromResult(new RtDataPolicyTable(rules)));
        return new DataSecurityFilterFactory(resolver, ckCache).CreateAsync(repository, caller);
    }

    private static void AssertNoAuditEntries(RtDataSecurityQueryFilter? filter)
    {
        Assert.NotNull(filter);
        Assert.Contains(AuditEntryType, filter.ProtectedCkTypeIds);
        Assert.DoesNotContain(AuditEntryType, filter.AllowedCkTypeIds);
        Assert.DoesNotContain(AuditEntryType, filter.OwnedOnlyCkTypeIds);
    }

    [Fact]
    public async Task ATenantThatProtectsAType_HidesAuditEntriesFromEveryCaller()
    {
        AssertNoAuditEntries(await CreateAsync(Outsider, Rule(DocType)));

        var reader = await CreateAsync(Reader, Rule(DocType));
        AssertNoAuditEntries(reader);
        Assert.Contains(DocType, reader!.AllowedCkTypeIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APolicyThatGrantsTheEntryType_DoesNotOpenIt(bool ownedOnly)
    {
        AssertNoAuditEntries(await CreateAsync(Reader, Rule(DocType), Rule(AuditEntryType, ownedOnly)));
    }

    [Fact]
    public async Task AGrantThroughABaseType_DoesNotOpenIt()
    {
        var entity = Graph("System-2.9.0/Entity-1", null, "System-2.9.0/DocumentAuditEntry-1");
        var entry = Graph("System-2.9.0/DocumentAuditEntry-1", "System-2.9.0/Entity-1");
        var ckCache = A.Fake<ICkCacheService>();
        Register(ckCache, "System/Entity", entity);
        Register(ckCache, AuditEntryType, entry);

        AssertNoAuditEntries(await CreateAsync(ckCache, Reader, Rule("System/Entity")));
    }

    [Fact]
    public void TheWriteGuard_KeepsEntriesVisible_SoTheAppendOnlyLockAnswers()
    {
        var access = DataPermissionRules.ClassifyType([AuditEntryType], new RtDataPolicyTable([Rule(DocType)]), Outsider);

        Assert.Equal(RtDataAccessLevel.Open, access.EnforcedRead);
    }

    private static void Register(ICkCacheService ckCache, string rtId, CkTypeGraph graph)
    {
        CkTypeGraph? found = graph;
        A.CallTo(() => ckCache.TryGetRtCkType(Tenant, new RtCkId<CkTypeId>(rtId), out found)).Returns(true)
            .AssignsOutAndRefParameters(graph);
        A.CallTo(() => ckCache.TryGetCkType(Tenant, graph.CkTypeId, out found)).Returns(true)
            .AssignsOutAndRefParameters(graph);
    }

    private static CkTypeGraph Graph(string id, string? baseId, params string[] derived) =>
        new(new CkId<CkTypeId>(id), isAbstract: false, isFinal: false, isCollectionRoot: false, baseTypes: [],
            derivedFromCkTypeId: baseId == null ? null : new CkId<CkTypeId>(baseId), definingCollectionRootCkTypeId: null,
            derivedTypes: derived.Select(d =>
                new CkGraphTypeInheritance(new CkId<CkTypeId>(d), new CkId<CkTypeId>(id), 0)).ToList(),
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: "test",
            enableChangeStreamPreAndPostImages: false);

    [Fact]
    public async Task ASystemSession_IsNotFiltered()
    {
        Assert.Null(await CreateAsync(RtSecurityContext.System, Rule(DocType)));
    }

    [Fact]
    public async Task ATenantWithoutPolicies_IsNotFiltered()
    {
        Assert.Null(await CreateAsync(Outsider));
    }

    [Fact]
    public async Task ATenantWithAuditOnlyPolicies_ProtectsNothing()
    {
        var filter = await CreateAsync(Outsider, Rule(DocType, auditOnly: true));

        Assert.NotNull(filter);
        Assert.False(filter.HasEnforcement);
    }
}
