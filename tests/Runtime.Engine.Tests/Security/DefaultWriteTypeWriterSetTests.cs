using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Configuration;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     The replacement writer sets of the default writer rule (<see cref="RtDefaultWritePolicy.RolesByType" />): the
///     deploy-deciding System.Communication types (DeployableWorkload and every derived type, DeploymentSite,
///     HelmRepositoryConfiguration, ServiceAccountConfiguration) and the configurations that decide where a pipeline's
///     tokens go (AiConfiguration, McpConfiguration) are written only by CommunicationManagement or
///     TenantManagement, although the broad writer set admits Development and DataModelManagement. One test per abuse
///     case of the invariant; the regressions: other System.Communication types keep the broad set, the sets are staged
///     with their own mode, and an entry of a derived type can only narrow, never widen, its base type's set.
/// </summary>
public class DefaultWriteTypeWriterSetTests
{
    private const string Tenant = "tenant1";
    private const string CommunicationManagement = "CommunicationManagement";
    private const string TenantManagement = "TenantManagement";
    private const string DataModelManagement = "DataModelManagement";
    private const string Development = "Development";

    private static RtDefaultWritePolicy Policy(RtDefaultWriteMode mode = RtDefaultWriteMode.Enforce,
        RtDefaultWriteMode typeRolesMode = RtDefaultWriteMode.Enforce,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? rolesByType = null) =>
        new(mode, RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel,
            rolesByType ?? RtDefaultWritePolicy.DefaultRolesByType, typeRolesMode);

    private static ICkCacheService Cache()
    {
        var cache = A.Fake<ICkCacheService>();
        Register(cache, Tenant);
        return cache;
    }

    private static IReadOnlyList<DefaultWriteViolation> Find(RtDefaultWritePolicy policy, RtSecurityContext caller,
        params TypeWriteTarget[] targets) =>
        DefaultWriteGuard.Find(Cache(), Tenant, caller, PolicyTable(), policy, targets);

    private static IReadOnlyList<DefaultWriteViolation> Find(RtSecurityContext caller,
        params TypeWriteTarget[] targets) => Find(Policy(), caller, targets);

    private static TypeWriteTarget Create(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationCreate, ExactType: true);

    private static TypeWriteTarget Update(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationUpdate);

    private static TypeWriteTarget Delete(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationDelete);

    private static TypeWriteTarget Associate(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationAssociation);

    private static string Name(RtCkId<CkTypeId> id) => $"{id.ModelId}/{id.ElementId.Name}";

    private static void AssertRefusedByTypeSet(IReadOnlyList<DefaultWriteViolation> violations, string type,
        RtDefaultWriteMode mode = RtDefaultWriteMode.Enforce)
    {
        var violation = Assert.Single(violations);
        Assert.True(violation.ByTypeWriterSet);
        Assert.Equal(type, Name(violation.CkTypeId));
        Assert.Equal(mode, violation.Mode);
        Assert.Equal(new[] { CommunicationManagement, TenantManagement }, violation.WriterRoles);
    }

    public static TheoryData<string, string> GuardedTypesAndOperations()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in new[]
                 {
                     DeployableWorkloadType, AdapterType, ApplicationType, AdapterPoolType, EdgeWorkloadType,
                     DeploymentSiteType, HelmRepositoryType, ServiceAccountType, CommunicationAiConfigurationType,
                     McpConfigurationType
                 })
        {
            foreach (var operation in new[]
                     {
                         TypeWriteAccessGuard.OperationCreate, TypeWriteAccessGuard.OperationUpdate,
                         TypeWriteAccessGuard.OperationDelete, TypeWriteAccessGuard.OperationAssociation
                     })
            {
                data.Add(type, operation);
            }
        }

        return data;
    }

    // Abuse cases 1-5: a broad writer (DataModelManagement, Development) writes a deploy-deciding type.
    [Theory]
    [MemberData(nameof(GuardedTypesAndOperations))]
    public void BroadWriterWithoutCommunicationRole_IsRefusedOnEveryGuardedTypeAndOperation(string type,
        string operation)
    {
        var target = new TypeWriteTarget(Rt(type), OctoObjectId.GenerateNewId(), operation,
            ExactType: operation == TypeWriteAccessGuard.OperationCreate);

        AssertRefusedByTypeSet(Find(Caller(DataModelManagement), target), type);
        AssertRefusedByTypeSet(Find(Caller(Development), target), type);
    }

    [Theory]
    [InlineData(CommunicationManagement)]
    [InlineData(TenantManagement)]
    public void CommunicationOrTenantManagement_WritesEveryGuardedType(string role)
    {
        Assert.Empty(Find(Caller(role), Create(ApplicationType), Update(AdapterType), Delete(DeploymentSiteType),
            Update(HelmRepositoryType), Update(ServiceAccountType), Associate(AdapterPoolType),
            Delete(DeployableEntityType)));
    }

    // Abuse case 6: a write naming an unguarded base type that may reach a stored entity of a guarded derived type.
    [Fact]
    public void WriteNamingABaseType_ThatReachesAGuardedDerivedType_IsRefused()
    {
        var violation = Assert.Single(Find(Caller(DataModelManagement), Delete(DeployableEntityType)));

        Assert.True(violation.ByTypeWriterSet);
        Assert.Equal(DeployableWorkloadType, Name(violation.CkTypeId));
    }

    [Fact]
    public void ExactCreateOfAnUnguardedSiblingInTheSameCollectionRoot_KeepsTheBroadSet()
    {
        Assert.Empty(Find(Caller(DataModelManagement), Create(PipelineType), Update(MqttConfigurationType)));
    }

    // Abuse case 7: an association edge whose target end is a guarded type.
    [Fact]
    public void AssociationToAGuardedEnd_IsRefused()
    {
        var violations = Find(Caller(DataModelManagement), Associate(MqttConfigurationType),
            Associate(HelmRepositoryType));

        AssertRefusedByTypeSet(violations, HelmRepositoryType);
    }

    // Abuse case 8: a type of another model that derives from DeployableWorkload inherits the set.
    [Fact]
    public void TypeOfAnotherModelDerivedFromAGuardedType_InheritsTheSet()
    {
        AssertRefusedByTypeSet(Find(Caller(DataModelManagement, "Custom.Admin"), Create(EdgeWorkloadType)),
            EdgeWorkloadType);
    }

    // Odin's condition 3: an entry of a derived type can narrow, never widen, its base type's set.
    [Fact]
    public void EntryOfADerivedType_CannotWidenTheBaseTypeSet()
    {
        var widening = Policy(rolesByType: new Dictionary<string, IReadOnlyList<string>>
        {
            ["System.Communication/DeployableWorkload"] = [CommunicationManagement, TenantManagement],
            ["Custom/EdgeWorkload"] = [DataModelManagement]
        });

        var violation = Assert.Single(Find(widening, Caller(DataModelManagement), Update(EdgeWorkloadType)));
        Assert.True(violation.ByTypeWriterSet);
        Assert.Empty(violation.WriterRoles);
        // The base type itself keeps its own set.
        Assert.Single(Find(widening, Caller(DataModelManagement), Update(AdapterType)));
    }

    [Fact]
    public void EntryOfADerivedType_CanNarrowTheBaseTypeSet()
    {
        var narrowing = Policy(rolesByType: new Dictionary<string, IReadOnlyList<string>>
        {
            ["System.Communication/DeployableWorkload"] = [CommunicationManagement, TenantManagement],
            ["Custom/EdgeWorkload-1"] = [TenantManagement]
        });

        var violation = Assert.Single(Find(narrowing, Caller(CommunicationManagement), Update(EdgeWorkloadType)));
        Assert.Equal(new[] { TenantManagement }, violation.WriterRoles);
        Assert.Empty(Find(narrowing, Caller(TenantManagement), Update(EdgeWorkloadType)));
        Assert.Empty(Find(narrowing, Caller(CommunicationManagement), Update(AdapterType)));
    }

    // Abuse case 9: a data policy grant does not stand in for the replacement set.
    [Fact]
    public void EnforcedDataPolicyGrantOnAGuardedType_DoesNotAdmitTheCaller()
    {
        var table = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("workloads", [DeployableWorkloadType],
                [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete], OwnedOnly: false, AuditOnly: false,
                GrantedRoleNames: [DataModelManagement]),
            new RtDataPolicyRule("sites.audit", [DeploymentSiteType], [RtDataAction.Write], OwnedOnly: false,
                AuditOnly: true, GrantedRoleNames: [DataModelManagement])
        ]);

        var violations = DefaultWriteGuard.Find(Cache(), Tenant, Caller(DataModelManagement), table, Policy(),
            [Update(ApplicationType), Update(DeploymentSiteType)]);

        Assert.Equal(2, violations.Count);
        Assert.All(violations, v => Assert.True(v.ByTypeWriterSet));
    }

    // Abuse case 10: the replacement set has its own mode.
    [Fact]
    public void BroadRuleOff_TypeSetEnforce_StillRefuses()
    {
        AssertRefusedByTypeSet(
            Find(Policy(RtDefaultWriteMode.Off, RtDefaultWriteMode.Enforce), Caller(), Update(ApplicationType)),
            ApplicationType);
        Assert.Empty(Find(Policy(RtDefaultWriteMode.Off, RtDefaultWriteMode.Enforce), Caller(),
            Update(DashboardType)));
    }

    [Fact]
    public void TypeSetAuditOnly_BroadEnforce_AuditsABroadWriter_AndStillRefusesARoleLessCaller()
    {
        var policy = Policy(RtDefaultWriteMode.Enforce, RtDefaultWriteMode.AuditOnly);

        AssertRefusedByTypeSet(Find(policy, Caller(DataModelManagement), Update(ApplicationType)), ApplicationType,
            RtDefaultWriteMode.AuditOnly);
        AssertRefusedByTypeSet(Find(policy, Caller(), Update(ApplicationType)), ApplicationType);
    }

    [Fact]
    public void TypeSetOff_FallsBackToTheBroadSet()
    {
        var policy = Policy(RtDefaultWriteMode.Enforce, RtDefaultWriteMode.Off);

        Assert.Empty(Find(policy, Caller(DataModelManagement), Update(ApplicationType)));
        var violation = Assert.Single(Find(policy, Caller(), Update(ApplicationType)));
        Assert.False(violation.ByTypeWriterSet);
    }

    [Fact]
    public void ModeOfASingleEntry_ArmsOnlyThatEntry()
    {
        var policy = new RtDefaultWritePolicy(RtDefaultWriteMode.AuditOnly, RtDefaultWritePolicy.DefaultRoles,
            RtDefaultWritePolicy.DefaultRolesByModel, new Dictionary<string, IReadOnlyList<string>>
            {
                ["System.Communication/DeployableWorkload"] = [CommunicationManagement, TenantManagement],
                ["System.Communication/DeploymentSite"] = [CommunicationManagement, TenantManagement]
            }, RtDefaultWriteMode.AuditOnly,
            new Dictionary<string, RtDefaultWriteMode> { ["System.Communication/DeployableWorkload"] = RtDefaultWriteMode.Enforce });

        AssertRefusedByTypeSet(Find(policy, Caller(DataModelManagement), Update(AdapterType)), AdapterType);
        AssertRefusedByTypeSet(Find(policy, Caller(DataModelManagement), Update(DeploymentSiteType)),
            DeploymentSiteType, RtDefaultWriteMode.AuditOnly);
        Assert.False(DefaultWriteGuard.IsOff(new RtDefaultWritePolicy(RtDefaultWriteMode.Off, [], null, policy.RolesByType
            .ToDictionary(kv => $"{kv.Key.ModelId}/{kv.Key.TypeName}", kv => (IReadOnlyList<string>)kv.Value.ToList()),
            RtDefaultWriteMode.Off,
            new Dictionary<string, RtDefaultWriteMode> { ["System.Communication/DeploymentSite"] = RtDefaultWriteMode.Enforce })));
    }

    [Fact]
    public void SystemSession_IsNeverJudged()
    {
        Assert.Empty(Find(RtSecurityContext.System, Update(ApplicationType), Delete(HelmRepositoryType)));
    }

    [Fact]
    public void Message_Is179_AndNamesTypeAndRoles_NeverValues()
    {
        var violation = Assert.Single(Find(Caller(DataModelManagement), Update(ApplicationType)));

        var message = DefaultWriteGuard.ToMessage(violation, RtPrincipalKind.Client, [DataModelManagement]);

        Assert.Equal(179, message.MessageNumber);
        Assert.Equal(ApplicationType, message.Parameters["ckTypeId"]);
        Assert.Equal("CommunicationManagement, TenantManagement", message.Parameters["writerRoles"]);
        Assert.Equal(DataModelManagement, message.Parameters["roles"]);
    }

    // Odin's condition 2: the default changes no write on an existing cluster (AuditOnly only reports).
    [Fact]
    public void Defaults_StageTheTypeSetsInAuditOnly()
    {
        var options = new RtDefaultWriteOptions();
        var policy = options.ToPolicy();

        Assert.Equal(RtDefaultWriteMode.AuditOnly, policy.TypeRolesMode);
        Assert.Equal(RtDefaultWriteMode.AuditOnly, RtDefaultWritePolicy.Default.TypeRolesMode);
        Assert.Equal(6, policy.RolesByType.Count);
        var withBroadEnforce = new RtDefaultWriteOptions { Mode = RtDefaultWriteMode.Enforce }.ToPolicy();
        var violation = Assert.Single(Find(withBroadEnforce, Caller(DataModelManagement), Update(ApplicationType)));
        Assert.Equal(RtDefaultWriteMode.AuditOnly, violation.Mode);
    }

    public static TheoryData<string, string> TokenDecidingTypesAndOperations()
    {
        var data = new TheoryData<string, string>();
        foreach (var type in TokenDecidingTypes)
        {
            foreach (var operation in new[]
                     {
                         TypeWriteAccessGuard.OperationCreate, TypeWriteAccessGuard.OperationUpdate,
                         TypeWriteAccessGuard.OperationDelete, TypeWriteAccessGuard.OperationAssociation
                     })
            {
                data.Add(type, operation);
            }
        }

        return data;
    }

    private static readonly string[] TokenDecidingTypes =
        [CommunicationAiConfigurationType, McpConfigurationType, ServiceAccountType];

    private static readonly RtDefaultWriteOptions[] RelaxedClusters =
    [
        new(),
        new() { Mode = RtDefaultWriteMode.Off, TypeRolesMode = RtDefaultWriteMode.Off },
        new()
        {
            TypeRolesModeByType = new Dictionary<string, RtDefaultWriteMode>
            {
                ["System.Communication/AiConfiguration"] = RtDefaultWriteMode.AuditOnly,
                ["System.Communication_McpConfiguration"] = RtDefaultWriteMode.Off,
                ["System.Communication/ServiceAccountConfiguration"] = RtDefaultWriteMode.AuditOnly
            }
        }
    ];

    [Theory]
    [MemberData(nameof(TokenDecidingTypesAndOperations))]
    public void PipelineEditor_IsRefusedATokenDecidingConfiguration_WhateverTheClusterMode(string type,
        string operation)
    {
        var target = new TypeWriteTarget(Rt(type), OctoObjectId.GenerateNewId(), operation,
            ExactType: operation == TypeWriteAccessGuard.OperationCreate);

        foreach (var cluster in RelaxedClusters)
        {
            var policy = cluster.ToPolicy();
            AssertRefusedByTypeSet(Find(policy, Caller(Development), target), type);
            AssertRefusedByTypeSet(Find(policy, Caller(DataModelManagement), target), type);
        }
    }

    [Theory]
    [InlineData(CommunicationManagement)]
    [InlineData(TenantManagement)]
    public void CommunicationOrTenantManagement_WritesATokenDecidingConfiguration_WhateverTheClusterMode(string role)
    {
        foreach (var cluster in RelaxedClusters)
        {
            var policy = cluster.ToPolicy();
            foreach (var type in TokenDecidingTypes)
            {
                Assert.Empty(Find(policy, Caller(role), Create(type), Update(type), Delete(type), Associate(type)));
            }
        }
    }

    [Fact]
    public void ConfiguredWriterSetOfATokenDecidingConfiguration_CanOnlyNarrow()
    {
        var policy = new RtDefaultWriteOptions
        {
            RolesByType = new Dictionary<string, string[]>
            {
                ["System.Communication/AiConfiguration"] = [Development, TenantManagement],
                ["System.Communication/McpConfiguration"] = [Development],
                ["System.Communication_ServiceAccountConfiguration"] = [CommunicationManagement]
            }
        }.ToPolicy();

        var aiViolation = Assert.Single(Find(policy, Caller(Development), Update(CommunicationAiConfigurationType)));
        Assert.Equal(RtDefaultWriteMode.Enforce, aiViolation.Mode);
        Assert.Empty(Find(policy, Caller(TenantManagement), Update(CommunicationAiConfigurationType)));
        var mcpViolation = Assert.Single(Find(policy, Caller(Development), Update(McpConfigurationType)));
        Assert.Equal(RtDefaultWriteMode.Enforce, mcpViolation.Mode);
        Assert.Single(Find(policy, Caller(TenantManagement), Update(ServiceAccountType)));
        Assert.Empty(Find(policy, Caller(CommunicationManagement), Update(ServiceAccountType)));
    }

    [Fact]
    public void UsesLinkFromAPipeline_ToATokenDecidingConfiguration_IsRefusedOnTheConfigurationEnd()
    {
        foreach (var type in TokenDecidingTypes)
        {
            var violations = Find(new RtDefaultWriteOptions().ToPolicy(), Caller(Development),
                Associate(PipelineType), Associate(type));

            AssertRefusedByTypeSet(violations, type);
        }
    }

    [Fact]
    public void OffPolicy_StillRefusesAPipelineEditorATokenDecidingConfiguration()
    {
        foreach (var type in TokenDecidingTypes)
        {
            AssertRefusedByTypeSet(Find(RtDefaultWritePolicy.Off, Caller(Development), Update(type)), type);
            Assert.Empty(Find(RtDefaultWritePolicy.Off, Caller(CommunicationManagement), Update(type)));
        }
    }

    [Fact]
    public void PolicyBuiltWithoutTypeSets_StillRefusesAPipelineEditorATokenDecidingConfiguration()
    {
        var policyWithoutTypeSets = new RtDefaultWritePolicy(RtDefaultWriteMode.AuditOnly,
            RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel);

        foreach (var type in TokenDecidingTypes)
        {
            AssertRefusedByTypeSet(Find(policyWithoutTypeSets, Caller(DataModelManagement), Create(type)), type);
            Assert.Empty(Find(policyWithoutTypeSets, Caller(TenantManagement), Create(type)));
        }
    }

    [Fact]
    public void OffPolicy_JudgesATenantWithTokenDecidingTypes_AndSkipsATenantWithoutThem()
    {
        var tenantWithoutCommunicationTypes = A.Fake<ICkCacheService>();
        A.CallTo(() => tenantWithoutCommunicationTypes.GetCkTypes(Tenant)).Returns([]);

        Assert.False(DefaultWriteGuard.IsOff(RtDefaultWritePolicy.Off));
        Assert.False(DefaultWriteGuard.IsOffForTenant(RtDefaultWritePolicy.Off, Cache(), Tenant));
        Assert.True(DefaultWriteGuard.IsOffForTenant(RtDefaultWritePolicy.Off, tenantWithoutCommunicationTypes,
            Tenant));
        Assert.False(DefaultWriteGuard.IsOffForTenant(Policy(RtDefaultWriteMode.AuditOnly),
            tenantWithoutCommunicationTypes, Tenant));
    }

    [Fact]
    public void HostConfiguration_BindsTypeSetsInBothKeyForms_AndTheirMode()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DataPermissions:DefaultWriters:TypeRolesMode"] = "Enforce",
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication/DeployableWorkload:0"] =
                TenantManagement,
            ["DataPermissions:DefaultWriters:RolesByType:System.Communication_DeploymentSite:0"] = TenantManagement
        }).Build();
        var options = new RtDefaultWriteOptions();
        configuration.GetSection(RtDefaultWriteOptions.SectionName).Bind(options);

        var policy = options.ToPolicy();

        Assert.Equal(RtDefaultWriteMode.Enforce, policy.TypeRolesMode);
        Assert.Equal(6, policy.RolesByType.Count); // merged onto the defaults: two replaced, four kept
        Assert.Contains(("System.Communication", "DeploymentSite"), policy.RolesByType.Keys);
        Assert.Single(Find(policy, Caller(CommunicationManagement), Update(AdapterType)));
        Assert.Empty(Find(policy, Caller(CommunicationManagement), Update(HelmRepositoryType)));
    }

    [Theory]
    [InlineData("System.Communication/DeployableWorkload", "System.Communication", "DeployableWorkload")]
    [InlineData("System.Communication@4/DeployableWorkload-2", "System.Communication", "DeployableWorkload")]
    [InlineData("System.Communication_DeployableWorkload", "System.Communication", "DeployableWorkload")]
    public void TypeKeys_AreParsedWithoutVersions(string key, string model, string type)
    {
        Assert.True(RtDefaultWritePolicy.TryParseTypeKey(key, out var parsed));
        Assert.Equal((model, type), parsed);
    }

    // Odin, after review round 2: a key that parses but names no existing type (a misspelt type name) must not replace
    // the defaults: the configured map is merged onto them, so the protection of the real type stays.
    [Theory]
    [InlineData("System.Communication/DeployableWorkLoad")]
    [InlineData("System.Communication_DeployableWorkloads")]
    public void MisspeltTypeName_KeepsTheDefaultEntries(string key)
    {
        var policy = new RtDefaultWriteOptions
        {
            TypeRolesMode = RtDefaultWriteMode.Enforce,
            RolesByType = new Dictionary<string, string[]> { [key] = ["DataModelManagement"] }
        }.ToPolicy();

        Assert.Equal(7, policy.RolesByType.Count);
        Assert.Contains(("System.Communication", "DeployableWorkload"), policy.RolesByType.Keys);
        var violation = Assert.Single(Find(policy, Caller(DataModelManagement), Update(AdapterType)));
        Assert.True(violation.ByTypeWriterSet);
        Assert.Equal(RtDefaultWriteMode.Enforce, violation.Mode);
    }

    // Odin after the full review: an undefined mode (a numeric value an environment variable binds) is taken as Enforce,
    // never as Off, and the resolver warns once naming the settings, never their values.
    [Fact]
    public void UndefinedModes_FailClosed_AndAreWarnedByName()
    {
        var options = new RtDefaultWriteOptions
        {
            TypeRolesMode = (RtDefaultWriteMode)3,
            TypeRolesModeByType = new Dictionary<string, RtDefaultWriteMode>
            {
                ["System.Communication/DeploymentSite"] = (RtDefaultWriteMode)7
            }
        };
        var policy = options.ToPolicy();

        Assert.Equal(RtDefaultWriteMode.Enforce, policy.TypeRolesMode);
        Assert.Equal(RtDefaultWriteMode.Enforce, policy.TypeRolesModeOf(("System.Communication", "DeploymentSite")));
        Assert.Equal(new[] { "TypeRolesMode", "TypeRolesModeByType:System.Communication/DeploymentSite" },
            policy.UndefinedModeSettings);
        var violation = Assert.Single(Find(policy, Caller(DataModelManagement), Update(ApplicationType)));
        Assert.Equal(RtDefaultWriteMode.Enforce, violation.Mode);

        var logger = new WarningCapture();
        var resolver = new DataPermissionResolver(logger, A.Fake<ICkCacheService>(),
            Microsoft.Extensions.Options.Options.Create(options));

        Assert.Equal(RtDefaultWriteMode.Enforce, resolver.DefaultWritePolicy.TypeRolesMode);
        var warning = Assert.Single(logger.Warnings);
        Assert.Contains("TypeRolesModeByType:System.Communication/DeploymentSite", warning);
        Assert.DoesNotContain("7", warning.Replace("DataPermissions:DefaultWriters", ""));
    }

    private sealed class WarningCapture : Microsoft.Extensions.Logging.ILogger<DataPermissionResolver>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel,
            Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    // Review round 1, finding 2: a misspelt key must not silently remove the protections (a set map replaces the
    // defaults): the rule refuses to start with it.
    [Theory]
    [InlineData("")]
    [InlineData("DeployableWorkload")]
    [InlineData("/DeployableWorkload")]
    [InlineData("System.Communication.DeployableWorkload")]
    public void InvalidTypeKeys_FailClosed(string key)
    {
        Assert.False(RtDefaultWritePolicy.TryParseTypeKey(key, out _));
        Assert.Throws<ArgumentException>(() => new RtDefaultWriteOptions
        {
            RolesByType = new Dictionary<string, string[]> { [key] = ["TenantManagement"] }
        }.ToPolicy());
        Assert.Throws<ArgumentException>(() => new RtDefaultWriteOptions
        {
            TypeRolesModeByType = new Dictionary<string, RtDefaultWriteMode> { [key] = RtDefaultWriteMode.Enforce }
        }.ToPolicy());
    }

    // Review round 1, finding 1: with the broad rule in AuditOnly and the communication entries enforced (what the
    // asset repository's lower bound sets), a caller without any broad role names a base type: the AuditOnly
    // violation of the base type must not hide the Enforce violation of a derived, guarded type.
    [Theory]
    [InlineData(TypeWriteAccessGuard.OperationDelete)]
    [InlineData(TypeWriteAccessGuard.OperationUpdate)]
    [InlineData(TypeWriteAccessGuard.OperationAssociation)]
    public void BaseTypeWrite_BroadAuditOnly_EnforcedEntry_IsEnforcedForTheDerivedType(string operation)
    {
        var policy = new RtDefaultWritePolicy(RtDefaultWriteMode.AuditOnly, RtDefaultWritePolicy.DefaultRoles,
            RtDefaultWritePolicy.DefaultRolesByModel, RtDefaultWritePolicy.DefaultRolesByType,
            RtDefaultWriteMode.AuditOnly,
            RtDefaultWritePolicy.DefaultRolesByType.Keys.ToDictionary(k => k, _ => RtDefaultWriteMode.Enforce));
        var target = new TypeWriteTarget(Rt(DeployableEntityType), OctoObjectId.GenerateNewId(), operation);

        var violation = Assert.Single(Find(policy, Caller("DashboardManagement"), target));

        Assert.Equal(RtDefaultWriteMode.Enforce, violation.Mode);
        Assert.True(violation.ByTypeWriterSet);
        Assert.Equal(DeployableWorkloadType, Name(violation.CkTypeId));
    }

    // Review round 1, finding 3: an entry still in its AuditOnly stage does not admit a role the broad set does not
    // hold while the broad rule is enforced; once the entry is enforced its set alone decides.
    [Fact]
    public void StagedEntry_DoesNotWidenTheEnforcedBroadSet()
    {
        var rolesByType = new Dictionary<string, IReadOnlyList<string>>
        {
            ["System.Communication/DeployableWorkload"] = ["WorkloadOperations"]
        };
        var staged = Policy(RtDefaultWriteMode.Enforce, RtDefaultWriteMode.AuditOnly, rolesByType);
        var enforced = Policy(RtDefaultWriteMode.Enforce, RtDefaultWriteMode.Enforce, rolesByType);

        var violation = Assert.Single(Find(staged, Caller("WorkloadOperations"), Update(ApplicationType)));
        Assert.False(violation.ByTypeWriterSet);
        Assert.Equal(RtDefaultWriteMode.Enforce, violation.Mode);
        Assert.Empty(Find(enforced, Caller("WorkloadOperations"), Update(ApplicationType)));
    }
}
