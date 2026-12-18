using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     A CK cache fake for the default writer rule tests: configuration types of several system models without any
///     protection (open by default before the rule), a type with <c>writeAccess</c> (channel writes), a type an enforced
///     data policy governs, a type an AuditOnly data policy grants, and a System.UI base type with a derived type in
///     another model.
/// </summary>
internal static class DefaultWriteTestModel
{
    internal const string DeployableWorkloadType = "System.Communication/DeployableWorkload";
    internal const string AdapterType = "System.Communication/Adapter";
    internal const string ApplicationType = "System.Communication/Application";
    internal const string AdapterPoolType = "System.Communication/AdapterPool";
    internal const string DeployableEntityType = "System.Communication/DeployableEntity";
    internal const string PipelineType = "System.Communication/Pipeline";
    internal const string DeploymentSiteType = "System.Communication/DeploymentSite";
    internal const string HelmRepositoryType = "System.Communication/HelmRepositoryConfiguration";
    internal const string ServiceAccountType = "System.Communication/ServiceAccountConfiguration";
    internal const string CommunicationAiConfigurationType = "System.Communication/AiConfiguration";
    internal const string McpConfigurationType = "System.Communication/McpConfiguration";
    internal const string MqttConfigurationType = "System.Communication/MqttConfiguration";
    internal const string EdgeWorkloadType = "Custom/EdgeWorkload";
    internal const string AgentEvalResultType = "System.Ai/AgentEvalResult";
    internal const string AiAgentConfigType = "System.Ai/AiAgentConfig";
    internal const string AiQuotaLimitType = "System.Ai/AiQuotaLimit";
    internal const string AgentQualityChannel = "System.Ai/AgentQuality";
    internal const string DashboardType = "System.UI/Dashboard";
    internal const string WidgetType = "System.UI/Widget";
    internal const string SpecialWidgetType = "Custom/SpecialWidget";
    internal const string BotJobType = "System.Bot/Job";
    internal const string NotificationType = "System.Notification/Template";
    internal const string AiConfigurationType = "System.Ai/Configuration";
    internal const string AgentHostType = "System.Ai/AgentHost";
    internal const string EmployeeType = "Basic/Employee";
    internal const string NoteType = "Basic/Note";

    internal const string AgentHostChannel = "System.Ai/AgentHostTools";
    internal const string PipelineServiceAccountRole = "System.Communication/PipelineServiceAccount";
    internal const string UsesAiConfigurationRole = "System.Ai/UsesAiConfiguration";
    internal const string DerivedAiConfigurationType = "Custom/TenantAiConfiguration";
    internal const string HrRole = "HrManagement";
    internal const string NoteRole = "NoteTaking";

    /// <summary>The types an external principal could write before the rule (the abuse cases of the finding).</summary>
    internal static readonly string[] OpenConfigurationTypes =
        [AdapterType, DashboardType, BotJobType, NotificationType, AiConfigurationType];

    /// <summary>
    ///     Workload types whose <c>writeAccess</c> admits the principal kinds <c>[Interactive, Client]</c> (as the
    ///     System.Communication model declares on DeployableWorkload): the kind admits, a writer role is still needed.
    /// </summary>
    internal static readonly string[] WorkloadTypes =
        [DeployableWorkloadType, AdapterType, ApplicationType, AdapterPoolType];

    internal static RtCkId<CkTypeId> Rt(string id) => new(id);

    private static CkId<CkTypeId> Ck(string rtId)
    {
        var parts = rtId.Split('/');
        return new CkId<CkTypeId>($"{parts[0]}-1.0.0/{parts[1]}");
    }

    internal static CkTypeGraph Graph(string rtId, CkTypeWriteAccessDto? writeAccess = null, string? baseRtId = null,
        params string[] derivedRtIds) =>
        GraphWithAssociations(rtId, writeAccess, baseRtId, derivedRtIds, new CkGraphDirectedAssociations([]));

    private static CkTypeGraph GraphWithAssociations(string rtId, CkTypeWriteAccessDto? writeAccess,
        string? baseRtId, string[] derivedRtIds, CkGraphDirectedAssociations associations)
    {
        var attrId = new CkId<CkAttributeId>($"{rtId.Split('/')[0]}-1.0.0/Name");
        var name = new CkTypeAttributeGraph(attrId,
            new CkTypeAttributeDto { CkAttributeId = attrId, AttributeName = "Name", IsOptional = true },
            new CkAttributeGraph(attrId,
                new CkAttributeDto { AttributeId = "Name", ValueType = AttributeValueTypesDto.String }));
        var baseTypes = baseRtId == null
            ? new List<CkGraphTypeInheritance>()
            : [new CkGraphTypeInheritance(Ck(rtId), Ck(baseRtId), 0)];
        return new CkTypeGraph(Ck(rtId), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: baseTypes, derivedFromCkTypeId: baseRtId == null ? null : Ck(baseRtId),
            definingCollectionRootCkTypeId: null,
            derivedTypes: derivedRtIds.Select(d => new CkGraphTypeInheritance(Ck(d), Ck(rtId), 0)).ToList(),
            definedAttributes: [],
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [name.CkAttributeId] = name },
            indexes: [], associations: associations, description: "test",
            enableChangeStreamPreAndPostImages: false, writeAccess: writeAccess);
    }

    private static CkGraphDirectedAssociations ToOneOut(string originRtId, string roleRtId, string targetRtId)
    {
        var roleParts = roleRtId.Split('/');
        var roleId = new CkId<CkAssociationRoleId>($"{roleParts[0]}-1.0.0/{roleParts[1]}");
        var outbound = new CkTypeAssociationGraph(roleParts[1], MultiplicitiesDto.ZeroOrOne, roleId, Ck(originRtId),
            Ck(targetRtId), null);
        return new CkGraphDirectedAssociations([], new CkGraphAssociationInheritance(),
            new CkGraphAssociationInheritance([outbound], []));
    }

    /// <summary>
    ///     Gives <see cref="AdapterType" /> the to-one role <see cref="PipelineServiceAccountRole" /> to
    ///     <see cref="ServiceAccountType" /> and <see cref="AiAgentConfigType" /> the to-one role
    ///     <see cref="UsesAiConfigurationRole" /> to <see cref="CommunicationAiConfigurationType" />.
    /// </summary>
    internal static void RegisterToOneConfigurationRoles(ICkCacheService ckCache, string tenantId)
    {
        var adapter = GraphWithAssociations(AdapterType, null, DeployableWorkloadType, [],
            ToOneOut(AdapterType, PipelineServiceAccountRole, ServiceAccountType));
        var aiAgent = GraphWithAssociations(AiAgentConfigType,
            new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] }, null, [],
            ToOneOut(AiAgentConfigType, UsesAiConfigurationRole, CommunicationAiConfigurationType));
        var derivedAiConfiguration = Graph(DerivedAiConfigurationType, null, CommunicationAiConfigurationType);
        foreach (var graph in new[] { adapter, aiAgent, derivedAiConfiguration })
        {
            var rtId = graph.CkTypeId.ToRtCkId();
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => ckCache.GetRtCkType(tenantId, rtId)).Returns(graph);
            A.CallTo(() => ckCache.TryGetRtCkType(tenantId, rtId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
            A.CallTo(() => ckCache.TryGetCkType(tenantId, graph.CkTypeId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        foreach (var roleRtId in new[] { PipelineServiceAccountRole, UsesAiConfigurationRole })
        {
            var roleParts = roleRtId.Split('/');
            A.CallTo(() => ckCache.GetRtCkAssociationRole(tenantId, new RtCkId<CkAssociationRoleId>(roleRtId)))
                .Returns(new CkAssociationRoleGraph(new CkId<CkAssociationRoleId>($"{roleParts[0]}-1.0.0/{roleParts[1]}"),
                    "usedBy", roleParts[1], MultiplicitiesDto.N, MultiplicitiesDto.ZeroOrOne, [],
                    new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(), "test"));
        }
    }

    /// <summary>Registers the types in <paramref name="ckCache" /> (a FakeItEasy fake) for <paramref name="tenantId" />.</summary>
    internal static void Register(ICkCacheService ckCache, string tenantId)
    {
        var graphs = new List<CkTypeGraph>
        {
            Graph(DeployableEntityType, null, null, DeployableWorkloadType, AdapterType, ApplicationType,
                AdapterPoolType, EdgeWorkloadType, PipelineType),
            Graph(PipelineType, null, DeployableEntityType),
            Graph(DeployableWorkloadType,
                new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive, CkWritePrincipals.Client] },
                DeployableEntityType, AdapterType, ApplicationType, AdapterPoolType, EdgeWorkloadType),
            Graph(EdgeWorkloadType, null, DeployableWorkloadType),
            Graph(DeploymentSiteType),
            Graph(HelmRepositoryType,
                new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive, CkWritePrincipals.Client] }),
            Graph(ServiceAccountType),
            Graph(CommunicationAiConfigurationType),
            Graph(McpConfigurationType),
            Graph(MqttConfigurationType),
            Graph(AdapterType, null, DeployableWorkloadType),
            Graph(ApplicationType, null, DeployableWorkloadType),
            Graph(AdapterPoolType, null, DeployableWorkloadType),
            Graph(AgentEvalResultType,
                new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Client], Channels = [AgentQualityChannel] }),
            Graph(AiAgentConfigType, new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] }),
            Graph(AiQuotaLimitType, new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] }),
            Graph(DashboardType),
            Graph(WidgetType, null, null, SpecialWidgetType),
            Graph(SpecialWidgetType, null, WidgetType),
            Graph(BotJobType),
            Graph(NotificationType),
            Graph(AiConfigurationType),
            Graph(AgentHostType, new CkTypeWriteAccessDto { Channels = [AgentHostChannel] }),
            Graph(EmployeeType),
            Graph(NoteType)
        };

        foreach (var graph in graphs)
        {
            var rtId = graph.CkTypeId.ToRtCkId();
            var graphOut = (CkTypeGraph?)graph;
            A.CallTo(() => ckCache.GetRtCkType(tenantId, rtId)).Returns(graph);
            A.CallTo(() => ckCache.TryGetRtCkType(tenantId, rtId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
            A.CallTo(() => ckCache.TryGetCkType(tenantId, graph.CkTypeId, out graphOut)).Returns(true)
                .AssignsOutAndRefParameters(graph);
        }

        A.CallTo(() => ckCache.GetCkTypes(tenantId)).Returns(graphs);
    }

    /// <summary>
    ///     The tenant's policies: an enforced policy grants <see cref="HrRole" /> write and delete on
    ///     <see cref="EmployeeType" />; an AuditOnly policy grants <see cref="NoteRole" /> write on <see cref="NoteType" />.
    /// </summary>
    internal static RtDataPolicyTable PolicyTable() => new(
    [
        new RtDataPolicyRule("hr.employee", [EmployeeType], [RtDataAction.Read, RtDataAction.Write, RtDataAction.Delete],
            OwnedOnly: false, AuditOnly: false, GrantedRoleNames: [HrRole]),
        new RtDataPolicyRule("notes.audit", [NoteType], [RtDataAction.Write], OwnedOnly: false, AuditOnly: true,
            GrantedRoleNames: [NoteRole])
    ]);

    internal static RtSecurityContext Caller(params string[] roles) =>
        RtSecurityContext.ForUser("caller-1", roles, RtPrincipalKind.Client);
}
