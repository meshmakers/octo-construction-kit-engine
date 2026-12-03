using System.Diagnostics.Metrics;
using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Tests.Secrets;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     AB#10489: the write invariant of the engine. A non-system write that targets an existing entity by rtId changes it
///     only when the entity is stored as the named type or a type derived from it - with or without data-policy rules -
///     so naming an unguarded sibling type of the same collection never reaches a guarded entity past <c>writeAccess</c>
///     or the default writer rule. The model mirrors the shared <c>System/Configuration</c> collection of the lane-stack
///     repro (AB#10489 comment 6721875): <c>System.Ai</c> governance types with channel- or Interactive-only blocks next
///     to the unguarded <c>MqttConfiguration</c>. The sibling declares the attributes it is used to write, so validation
///     passes and the answer comes from the stored-type step (the MCP path validated against the stored record).
/// </summary>
public class StoredTypeWriteInvariantTests : HiddenOrMissingWriteFixture
{
    private const string AgentHostChannel = "System.Ai/AgentHostTools";
    private const string MqttWriterRole = "MqttWriter";

    private const string ConfigurationRoot = "System/Configuration";
    private const string AiToolPolicy = "System.Ai/AiToolPolicy";
    private const string Mandate = "System.Ai/Mandate";
    private const string Agent = "System.Ai/Agent";
    private const string PromptNote = "System.Ai/PromptNote";
    private const string MqttConfiguration = "System.Communication/MqttConfiguration";
    private const string SftpConfiguration = "System.Communication/SftpConfiguration";
    private const string SealedSftpConfiguration = "System.Communication/SealedSftpConfiguration";
    private const string EntityRoot = "System/Entity";

    private const string ApprovalMode = "ApprovalMode";
    private const string ToolPattern = "ToolPattern";
    private const string RiskCeiling = "RiskCeiling";
    private const string WriteMode = "WriteMode";
    private const string Enabled = "Enabled";
    private const string Text = "Text";

    public StoredTypeWriteInvariantTests()
    {
        RegisterSharedConfigurationCollection();
    }

    private static CkId<CkTypeId> Ck(string rtId)
    {
        var parts = rtId.Split('/');
        return new CkId<CkTypeId>($"{parts[0]}-1.0.0/{parts[1]}");
    }

    private static RtCkId<CkTypeId> Rt(string rtId) => new(rtId);

    private static CkTypeAttributeGraph Attribute(string modelRtId, string name, AttributeValueTypesDto valueType)
    {
        var attrId = new CkId<CkAttributeId>($"{modelRtId.Split('/')[0]}-1.0.0/{name}");
        return new CkTypeAttributeGraph(attrId,
            new CkTypeAttributeDto { CkAttributeId = attrId, AttributeName = name, IsOptional = true },
            new CkAttributeGraph(attrId, new CkAttributeDto { AttributeId = name, ValueType = valueType }));
    }

    private static CkTypeGraph Concrete(string rtId, CkTypeWriteAccessDto? writeAccess,
        params (string Name, AttributeValueTypesDto ValueType)[] attributes)
    {
        var all = attributes.Select(a => Attribute(rtId, a.Name, a.ValueType))
            .ToDictionary(a => a.CkAttributeId, a => a);
        return new CkTypeGraph(Ck(rtId), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [new CkGraphTypeInheritance(Ck(rtId), Ck(ConfigurationRoot), 0)],
            derivedFromCkTypeId: Ck(ConfigurationRoot), definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: [], definedAttributes: [], allAttributes: all, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: rtId,
            enableChangeStreamPreAndPostImages: false, writeAccess: writeAccess);
    }

    private void RegisterSharedConfigurationCollection()
    {
        var channelOnly = new CkTypeWriteAccessDto { Channels = [AgentHostChannel] };
        var concreteTypes = new[]
        {
            Concrete(AiToolPolicy, channelOnly, (ApprovalMode, AttributeValueTypesDto.String)),
            Concrete(Mandate, channelOnly, (ToolPattern, AttributeValueTypesDto.String),
                (RiskCeiling, AttributeValueTypesDto.String), (WriteMode, AttributeValueTypesDto.String)),
            Concrete(Agent, new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] },
                (Enabled, AttributeValueTypesDto.Boolean)),
            Concrete(PromptNote, null, (Text, AttributeValueTypesDto.String)),
            Concrete(MqttConfiguration, null, (ApprovalMode, AttributeValueTypesDto.String),
                (ToolPattern, AttributeValueTypesDto.String), (RiskCeiling, AttributeValueTypesDto.String),
                (WriteMode, AttributeValueTypesDto.String), (Enabled, AttributeValueTypesDto.Boolean),
                (Text, AttributeValueTypesDto.String))
        };
        var root = new CkTypeGraph(Ck(ConfigurationRoot), isAbstract: true, isFinal: false, isCollectionRoot: true,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: concreteTypes.Select(t => new CkGraphTypeInheritance(t.CkTypeId, Ck(ConfigurationRoot), 0))
                .ToList(),
            definedAttributes: [], allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(),
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: ConfigurationRoot,
            enableChangeStreamPreAndPostImages: false);
        RegisterGraph(root);
        foreach (var concreteType in concreteTypes)
        {
            RegisterGraph(concreteType);
        }

        RegisterSftpWithASealedDerivedType();
        RegisterEntityRoot();
    }

    /// <summary>
    ///     A concrete base with a more restricted derived type, in the shared collection: <c>SftpConfiguration</c> (no
    ///     block) and <c>SealedSftpConfiguration</c> derived from it, which only the agent host channel may write.
    /// </summary>
    private void RegisterSftpWithASealedDerivedType()
    {
        var text = Attribute(SftpConfiguration, Text, AttributeValueTypesDto.String);
        var attributes = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [text.CkAttributeId] = text };
        var sftp = new CkTypeGraph(Ck(SftpConfiguration), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [new CkGraphTypeInheritance(Ck(SftpConfiguration), Ck(ConfigurationRoot), 0)],
            derivedFromCkTypeId: Ck(ConfigurationRoot), definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: [new CkGraphTypeInheritance(Ck(SealedSftpConfiguration), Ck(SftpConfiguration), 0)],
            definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: SftpConfiguration,
            enableChangeStreamPreAndPostImages: false);
        var sealedSftp = new CkTypeGraph(Ck(SealedSftpConfiguration), isAbstract: false, isFinal: true,
            isCollectionRoot: false,
            baseTypes:
            [
                new CkGraphTypeInheritance(Ck(SealedSftpConfiguration), Ck(SftpConfiguration), 0),
                new CkGraphTypeInheritance(Ck(SealedSftpConfiguration), Ck(ConfigurationRoot), 1)
            ],
            derivedFromCkTypeId: Ck(SftpConfiguration), definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: [], definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: SealedSftpConfiguration,
            enableChangeStreamPreAndPostImages: false,
            writeAccess: new CkTypeWriteAccessDto { Channels = [AgentHostChannel] });
        RegisterGraph(sftp);
        RegisterGraph(sealedSftp);
    }

    /// <summary>An abstract type above the collection roots, without a collection of its own.</summary>
    private void RegisterEntityRoot()
    {
        RegisterGraph(new CkTypeGraph(Ck(EntityRoot), isAbstract: true, isFinal: false, isCollectionRoot: false,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null, derivedTypes: [],
            definedAttributes: [], allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(),
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: EntityRoot,
            enableChangeStreamPreAndPostImages: false));
    }

    private RtEntity StoreAs(string storedType, params (string Name, object? Value)[] values)
    {
        var entity = new RtEntity(Rt(storedType), OctoObjectId.GenerateNewId());
        foreach (var (name, value) in values)
        {
            entity.SetAttributeRawValue(name, value);
        }

        StoredEntities[entity.RtId] = entity;
        return entity;
    }

    private static IOctoSession ClientSession(params string[] roles)
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext)
            .Returns(RtSecurityContext.ForUser("client-qa-noroles", roles, RtPrincipalKind.Client));
        return session;
    }

    private static IOctoSession ChannelSession()
    {
        var session = A.Fake<IOctoSecureSession>();
        A.CallTo(() => session.SecurityContext).Returns(RtSecurityContext
            .ForUser("agent-host", [], RtPrincipalKind.Client).WithWriteChannel(AgentHostChannel));
        return session;
    }

    private HiddenOrMissingTestRepository NoPolicyRepository(RtDefaultWritePolicy? defaultWritePolicy = null) =>
        HiddenOrMissingTestRepository.Create(Model, Collection, RtDataPolicyTable.Empty,
            defaultWritePolicy: defaultWritePolicy);

    private static RtEntity Payload(string namedType, OctoObjectId rtId, string attribute, object? value)
    {
        var entity = new RtEntity(Rt(namedType), rtId);
        entity.SetAttributeRawValue(attribute, value);
        return entity;
    }

    private static IEntityUpdateInfo<RtEntity> Update(string namedType, OctoObjectId rtId, string attribute,
        object? value) =>
        EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(Rt(namedType), rtId),
            Payload(namedType, rtId, attribute, value));

    private void AssertNotWritten(OctoObjectId rtId)
    {
        A.CallTo(() => Collection.UpdateOneAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntity>>.That.Matches(entities => entities.Any(entity => entity.RtId == rtId))))
            .MustNotHaveHappened();
        A.CallTo(() => Collection.ReplaceManyAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntity>>.That.Matches(entities => entities.Any(entity => entity.RtId == rtId))))
            .MustNotHaveHappened();
        A.CallTo(() => Collection.DeleteOneAsync(A<IOctoSession>._, rtId)).MustNotHaveHappened();
    }

    private static void AssertTypeWriteAccessDenied(Exception? exception)
    {
        var repositoryException = Assert.IsType<RuntimeRepositoryException>(exception);
        Assert.Contains(repositoryException.OperationResult!.Messages, m => m.MessageNumber == 144);
    }

    public static TheoryData<string, string, object?> GovernanceRewrites() =>
        new()
        {
            // Ariadne R2: AiToolPolicy.approvalMode Required -> Auto (the approval gate then fails open).
            { AiToolPolicy, ApprovalMode, "Auto" },
            // Ariadne R3: Agent.enabled false -> true (the kill switch of the entity layer).
            { Agent, Enabled, true },
            // Ariadne R4: the mandate's grants widened (tool pattern, risk ceiling, write mode).
            { Mandate, ToolPattern, "get_*" },
            { Mandate, RiskCeiling, "High" },
            { Mandate, WriteMode, "Direct" }
        };

    [Theory]
    [MemberData(nameof(GovernanceRewrites))]
    public async Task RoleLessClient_RewriteOfAGovernanceEntityNamedAsTheSibling_AnswersLikeMissingAndIsNotWritten(
        string storedType, string attribute, object? value)
    {
        var governed = StoreAs(storedType);
        var missingRtId = OctoObjectId.GenerateNewId();
        var repository = NoPolicyRepository();

        var siblingAnswer = await AnswerOfAsync(() => ApplyAsync(repository, ClientSession(),
            [Update(MqttConfiguration, governed.RtId, attribute, value)]), governed.RtId);
        var missingAnswer = await AnswerOfAsync(() => ApplyAsync(repository, ClientSession(),
            [Update(MqttConfiguration, missingRtId, attribute, value)]), missingRtId);

        AssertNotFound(siblingAnswer);
        Assert.Equal(missingAnswer, siblingAnswer);
        AssertNotWritten(governed.RtId);
    }

    [Theory]
    [MemberData(nameof(GovernanceRewrites))]
    public async Task RoleLessClient_RewriteNamedAsTheStoredType_IsRefusedByWriteAccess(string storedType,
        string attribute, object? value)
    {
        // The control: the same caller naming the stored type is refused by writeAccess, so the sibling name must not be
        // a way around it.
        var governed = StoreAs(storedType);

        var exception = await Record.ExceptionAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [Update(storedType, governed.RtId, attribute, value)]));

        AssertTypeWriteAccessDenied(exception);
        AssertNotWritten(governed.RtId);
    }

    [Theory]
    [MemberData(nameof(GovernanceRewrites))]
    public async Task McpPath_UpdateOneByIdNamedAsTheSibling_AnswersLikeMissingAndIsNotWritten(string storedType,
        string attribute, object? value)
    {
        // The MCP update_entity tool writes through UpdateOneRtEntityByIdAsync with the type the caller names.
        var governed = StoreAs(storedType);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().UpdateOneRtEntityByIdAsync(
            ClientSession(), Rt(MqttConfiguration), governed.RtId,
            Payload(MqttConfiguration, governed.RtId, attribute, value)));

        Assert.IsType<TestEntityNotFoundException>(exception);
        AssertNotWritten(governed.RtId);
    }

    public static TheoryData<string, DeleteStrategies> GovernanceDeletes() =>
        new()
        {
            // Ariadne R1 and R5: MCP delete_entity archives; an erase must be refused as well.
            { AiToolPolicy, DeleteStrategies.Archive },
            { AiToolPolicy, DeleteStrategies.Erase },
            { Mandate, DeleteStrategies.Archive },
            { Mandate, DeleteStrategies.Erase }
        };

    [Theory]
    [MemberData(nameof(GovernanceDeletes))]
    public async Task McpPath_DeleteOfAnAiToolPolicyOrMandateNamedAsTheSibling_AnswersLikeMissingAndIsNotDeleted(
        string storedType, DeleteStrategies strategy)
    {
        var governed = StoreAs(storedType);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().DeleteOneRtEntityByRtIdAsync(
            ClientSession(), Rt(MqttConfiguration), governed.RtId, new DeleteOptions { Strategy = strategy }));

        Assert.IsType<TestEntityNotFoundException>(exception);
        AssertNotWritten(governed.RtId);
        Assert.True(StoredEntities.ContainsKey(governed.RtId));
    }

    [Theory]
    [InlineData(AiToolPolicy)]
    [InlineData(Mandate)]
    public async Task WriteFunnel_DeleteNamedAsTheSibling_AnswersLikeMissing(string storedType)
    {
        var governed = StoreAs(storedType);

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(Rt(MqttConfiguration), governed.RtId))]),
            governed.RtId);

        AssertNotFound(answer);
        AssertNotWritten(governed.RtId);
    }

    [Fact]
    public async Task ReplaceNamedAsTheSibling_AnswersLikeMissingAndIsNotWritten()
    {
        var governed = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
        [
            EntityUpdateInfo<RtEntity>.CreateReplace(new RtEntityId(Rt(MqttConfiguration), governed.RtId),
                Payload(MqttConfiguration, governed.RtId, ApprovalMode, "Auto"))
        ]), governed.RtId);

        AssertNotFound(answer);
        AssertNotWritten(governed.RtId);
    }

    [Fact]
    public async Task DefaultWriterRuleEnforce_WriterOfTheSiblingOnly_CannotWriteTheStoredTypeThroughTheSibling()
    {
        // The writer set of System.Communication admits MqttWriter, the one of System.Ai does not.
        var policy = new RtDefaultWritePolicy(RtDefaultWriteMode.Enforce, [],
            new Dictionary<string, IReadOnlyList<string>> { ["System.Communication"] = [MqttWriterRole] });
        var note = StoreAs(PromptNote, (Text, "keep"));

        var direct = await Record.ExceptionAsync(() => ApplyAsync(NoPolicyRepository(policy),
            ClientSession(MqttWriterRole), [Update(PromptNote, note.RtId, Text, "changed")]));
        var throughSibling = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(policy),
            ClientSession(MqttWriterRole), [Update(MqttConfiguration, note.RtId, Text, "changed")]), note.RtId);

        var refused = Assert.IsType<RuntimeRepositoryException>(direct);
        Assert.Contains(refused.OperationResult!.Messages, m => m.MessageNumber == 178);
        AssertNotFound(throughSibling);
        AssertNotWritten(note.RtId);
    }

    [Fact]
    public async Task DefaultWriterRuleEnforce_WriterOfTheSibling_StillWritesTheSibling()
    {
        var policy = new RtDefaultWritePolicy(RtDefaultWriteMode.Enforce, [],
            new Dictionary<string, IReadOnlyList<string>> { ["System.Communication"] = [MqttWriterRole] });
        var mqtt = StoreAs(MqttConfiguration, (Text, "keep"));

        await ApplyAsync(NoPolicyRepository(policy), ClientSession(MqttWriterRole),
            [Update(MqttConfiguration, mqtt.RtId, Text, "changed")]);

        A.CallTo(() => Collection.UpdateOneAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AssociationEndNamedAsTheSibling_AnswersLikeMissing(bool atTheOrigin)
    {
        var governed = StoreAs(Mandate);
        var mqtt = StoreAs(MqttConfiguration);
        var governedEnd = new RtEntityId(Rt(MqttConfiguration), governed.RtId);
        var otherEnd = new RtEntityId(Rt(MqttConfiguration), mqtt.RtId);
        var association = atTheOrigin
            ? AssociationUpdateInfo.CreateInsert(governedEnd, otherEnd, new RtCkId<CkAssociationRoleId>("Test/Related"))
            : AssociationUpdateInfo.CreateInsert(otherEnd, governedEnd, new RtCkId<CkAssociationRoleId>("Test/Related"));

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(), [], [association]),
            governed.RtId);

        AssertNotFound(answer);
    }

    [Fact]
    public async Task StoredRecordWithoutAType_InASharedCollection_IsRefused()
    {
        // Fail closed: a record whose stored type cannot be judged is not written through any name.
        var untyped = new RtEntity { RtId = OctoObjectId.GenerateNewId() };
        StoredEntities[untyped.RtId] = untyped;

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [Update(MqttConfiguration, untyped.RtId, Text, "changed")]), untyped.RtId);

        AssertNotFound(answer);
        AssertNotWritten(untyped.RtId);
    }

    [Fact]
    public async Task UnderDataPolicies_TheTargetEndOfAnAssociation_IsJudgedToo()
    {
        // Before AB#10489 the policy path judged only the origin of an association change.
        var governed = StoreAs(Mandate);
        var mqtt = StoreAs(MqttConfiguration);
        var policies = new RtDataPolicyTable(
        [
            new RtDataPolicyRule("files.read", new HashSet<string> { "System/File" }, [RtDataAction.Read], false,
                true, new HashSet<string> { "Reader" })
        ]);
        var repository = HiddenOrMissingTestRepository.Create(Model, Collection, policies);

        var answer = await AnswerOfAsync(() => ApplyAsync(repository, ClientSession(), [],
        [
            AssociationUpdateInfo.CreateInsert(new RtEntityId(Rt(MqttConfiguration), mqtt.RtId),
                new RtEntityId(Rt(MqttConfiguration), governed.RtId), new RtCkId<CkAssociationRoleId>("Test/Related"))
        ]), governed.RtId);

        AssertNotFound(answer);
    }

    [Fact]
    public async Task TheChannelNamingTheStoredType_StillWrites()
    {
        var policy = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));

        await ApplyAsync(NoPolicyRepository(), ChannelSession(), [Update(AiToolPolicy, policy.RtId, ApprovalMode, "Auto")]);

        A.CallTo(() => Collection.UpdateOneAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task NamingTheBaseType_IsJudgedByTheBlocksOfEveryDerivedType()
    {
        // A base type names the whole subtree. The stored type lies in it, and writeAccess judges every derived block:
        // the channel of AiToolPolicy is not enough for the Interactive-only Agent in the same subtree.
        var policy = StoreAs(AiToolPolicy);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().DeleteOneRtEntityByRtIdAsync(
            ChannelSession(), Rt(ConfigurationRoot), policy.RtId, new DeleteOptions { Strategy = DeleteStrategies.Erase }));

        AssertTypeWriteAccessDenied(exception);
        AssertNotWritten(policy.RtId);
    }

    [Fact]
    public async Task SystemSession_IsNotJudged()
    {
        // Pipelines, blueprint seeds and migrations run on system sessions; they are trusted and read no stored type.
        var mqtt = StoreAs(MqttConfiguration, (Text, "keep"));

        await ApplyAsync(NoPolicyRepository(), SystemSession(), [Update(MqttConfiguration, mqtt.RtId, Text, "x")]);

        A.CallTo(() => Collection.DocumentsAsync(A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task BulkImport_UpsertNamedAsTheSibling_IsRefusedBeforeTheImport()
    {
        var governed = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().BulkInsertRtEntitiesAsync(
            ClientSession(), [Payload(MqttConfiguration, governed.RtId, ApprovalMode, "Auto")],
            new BulkOperationOptions()));

        Assert.IsType<TestEntityNotFoundException>(exception);
        A.CallTo(() => Collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task BulkAssociationImport_EndNamedAsTheSibling_IsRefused()
    {
        var governed = StoreAs(Mandate);
        var mqtt = StoreAs(MqttConfiguration);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().BulkRtAssociationsAsync(
            ClientSession(),
            [
                new RtAssociation
                {
                    OriginCkTypeId = Rt(MqttConfiguration), OriginRtId = mqtt.RtId,
                    TargetCkTypeId = Rt(MqttConfiguration), TargetRtId = governed.RtId,
                    AssociationRoleId = new RtCkId<CkAssociationRoleId>("Test/Related")
                }
            ], new BulkOperationOptions()));

        Assert.IsType<TestEntityNotFoundException>(exception);
    }

    [Fact]
    public async Task BulkUpsertNamedAsAConcreteBase_OfAStoredDerivedType_IsRefused()
    {
        // The type checks judge an upsert as exactly the named type, so naming the concrete base SftpConfiguration must
        // not replace a stored SealedSftpConfiguration, whose writeAccess admits only the agent host channel.
        var sealedRecord = StoreAs(SealedSftpConfiguration, (Text, "keep"));

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().BulkInsertRtEntitiesAsync(
            ClientSession(), [Payload(SftpConfiguration, sealedRecord.RtId, Text, "replaced")],
            new BulkOperationOptions()));

        Assert.IsType<TestEntityNotFoundException>(exception);
        A.CallTo(() => Collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task FunnelUpdateNamedAsAConcreteBase_IsJudgedByTheDerivedBlock()
    {
        // The control for the funnel: an update names the subtree, so writeAccess judges SealedSftpConfiguration too.
        var sealedRecord = StoreAs(SealedSftpConfiguration, (Text, "keep"));

        var exception = await Record.ExceptionAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [Update(SftpConfiguration, sealedRecord.RtId, Text, "changed")]));

        AssertTypeWriteAccessDenied(exception);
        AssertNotWritten(sealedRecord.RtId);
    }

    [Fact]
    public async Task BulkAssociationImport_EndNamedAsATypeTheCacheDoesNotKnow_FailsClosed()
    {
        var mqtt = StoreAs(MqttConfiguration);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().BulkRtAssociationsAsync(
            ClientSession(),
            [
                new RtAssociation
                {
                    OriginCkTypeId = Rt(MqttConfiguration), OriginRtId = mqtt.RtId,
                    TargetCkTypeId = Rt("System.Ai/NotInTheCache"), TargetRtId = OctoObjectId.GenerateNewId(),
                    AssociationRoleId = new RtCkId<CkAssociationRoleId>("Test/Related")
                }
            ], new BulkOperationOptions()));

        Assert.IsType<TestEntityNotFoundException>(exception);
    }

    [Fact]
    public async Task AssociationEndsNamedAsATypeAboveTheCollectionRoots_ReadNoStoredType()
    {
        // System/Entity has no collection; every record of its derived roots lies in its subtree, so nothing is read.
        var association = AssociationUpdateInfo.CreateInsert(
            new RtEntityId(Rt(EntityRoot), OctoObjectId.GenerateNewId()),
            new RtEntityId(Rt(EntityRoot), OctoObjectId.GenerateNewId()),
            new RtCkId<CkAssociationRoleId>("Test/Related"));

        await Record.ExceptionAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(), [], [association]));

        A.CallTo(() => Collection.DocumentsAsync(A<IOctoSession>._, A<IEnumerable<OctoObjectId>>._))
            .MustNotHaveHappened();
    }
    [Fact]
    public async Task FunnelInsertUnderTheSiblingWithAGuardedRtId_PlusAnAssociationToThatEnd_IsRefused()
    {
        // Tyr (PR #411, medium 3): an end the same change set inserts used to be exempt. Inserting MqttConfiguration with
        // the rtId of a stored Mandate and associating that end must not reach the Mandate. (The graph validation takes
        // such an end from the change set, so the stored-type step refuses it.)
        var governed = StoreAs(Mandate, (ToolPattern, "get_available_models"));
        var mqtt = StoreAs(MqttConfiguration);
        var insertedEnd = new RtEntityId(Rt(MqttConfiguration), governed.RtId);

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [EntityUpdateInfo<RtEntity>.CreateInsert(Payload(MqttConfiguration, governed.RtId, ToolPattern, "get_*"))],
            [
                AssociationUpdateInfo.CreateInsert(new RtEntityId(Rt(MqttConfiguration), mqtt.RtId), insertedEnd,
                    new RtCkId<CkAssociationRoleId>("Test/Related"))
            ]), governed.RtId);

        AssertNotFound(answer);
        AssertNotWritten(governed.RtId);
        Assert.Equal("get_available_models", StoredEntities[governed.RtId].GetAttributeValueOrDefault(ToolPattern));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FunnelUpdateOrDeleteNamedAsATypeTheCacheDoesNotKnow_IsRefusedByTheRuleValidation(bool delete)
    {
        // Fail closed in the write funnel: a named type the CK cache does not know cannot be judged. The entity rule
        // validation refuses it (message 3, CkTypeIdNotFound) before the stored-type step runs, and nothing is written.
        var governed = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));
        const string unknownType = "System.Ai/NotInTheCache";
        IEntityUpdateInfo<RtEntity> change = delete
            ? EntityUpdateInfo<RtEntity>.CreateDelete(new RtEntityId(Rt(unknownType), governed.RtId))
            : Update(unknownType, governed.RtId, ApprovalMode, "Auto");

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(), [change]),
            governed.RtId);

        Assert.True(answer.ExceptionType == nameof(RuntimeRepositoryException) && answer.MessageNumbers == "3",
            $"Expected CkTypeIdNotFound (message 3), got {answer}");
        AssertNotWritten(governed.RtId);
        Assert.Equal("Required", StoredEntities[governed.RtId].GetAttributeValueOrDefault(ApprovalMode));
    }

    [Fact]
    public async Task BulkImportOfAnEntityWithoutACkTypeId_FailsClosed_AndIsCounted()
    {
        // Tyr (PR #411, medium 2): a bulk entity without a type used to be skipped by the stored-type step.
        var governed = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));
        var untyped = new RtEntity { RtId = governed.RtId };
        untyped.SetAttributeRawValue(ApprovalMode, "Auto");
        var measurements = new List<string>();
        using var listener = ListenToRefusals(measurements);

        var exception = await Record.ExceptionAsync(() => NoPolicyRepository().BulkInsertRtEntitiesAsync(
            ClientSession(), [untyped], new BulkOperationOptions()));

        var refused = Assert.IsType<RuntimeRepositoryException>(exception);
        Assert.Contains("names no CK type", refused.Message);
        A.CallTo(() => Collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
        Assert.Contains($"{StoredTypeWriteRefusals.Paths.BulkImport}/{StoredTypeWriteRefusals.Reasons.UntypedTarget}",
            measurements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EntityChangePlusAssociationOnTheSameEndNamedAsTheSibling_IsAnsweredExactlyLikeAMissingEntity(
        bool delete)
    {
        // Kassandra (PR #411): one change set updates (or deletes) X under the sibling name and changes an association
        // with X as an end - a GraphQL update with association input does this. The answer for a sibling-stored X must
        // equal the answer for a missing X, and nothing is written. (This harness stubs the graph validation; the real
        // association-end path is covered by GraphRuleEngineTests and the engine-mongodb integration test.)
        var governed = StoreAs(Mandate, (ToolPattern, "get_available_models"));
        var mqtt = StoreAs(MqttConfiguration);
        var repository = NoPolicyRepository();

        Task ChangeAsync(OctoObjectId rtId)
        {
            var end = new RtEntityId(Rt(MqttConfiguration), rtId);
            IEntityUpdateInfo<RtEntity> change = delete
                ? EntityUpdateInfo<RtEntity>.CreateDelete(end)
                : Update(MqttConfiguration, rtId, ToolPattern, "get_*");
            return ApplyAsync(repository, ClientSession(), [change],
            [
                AssociationUpdateInfo.CreateInsert(new RtEntityId(Rt(MqttConfiguration), mqtt.RtId), end,
                    new RtCkId<CkAssociationRoleId>("Test/Related"))
            ]);
        }

        var missingRtId = OctoObjectId.GenerateNewId();
        var missingAnswer = await AnswerOfAsync(() => ChangeAsync(missingRtId), missingRtId);
        var siblingAnswer = await AnswerOfAsync(() => ChangeAsync(governed.RtId), governed.RtId);

        AssertNotFound(siblingAnswer);
        Assert.Equal(missingAnswer, siblingAnswer);
        AssertNotWritten(governed.RtId);
        Assert.Equal("get_available_models", StoredEntities[governed.RtId].GetAttributeValueOrDefault(ToolPattern));
    }

    [Fact]
    public async Task AConcreteTypeWithoutAResolvableRoot_IsReadAndJudged()
    {
        // Kassandra/Teiresias (PR #411): only an abstract type above the collection roots skips the read. A concrete
        // type without a defining root (an inconsistent CK cache) falls through to the fail-closed read.
        const string orphanType = "System.Communication/OrphanConfiguration";
        RegisterGraph(new CkTypeGraph(Ck(orphanType), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [], derivedFromCkTypeId: null, definingCollectionRootCkTypeId: null, derivedTypes: [],
            definedAttributes: [],
            allAttributes: new[] { Attribute(orphanType, ApprovalMode, AttributeValueTypesDto.String) }
                .ToDictionary(a => a.CkAttributeId, a => a),
            indexes: [], associations: new CkGraphDirectedAssociations([]), description: orphanType,
            enableChangeStreamPreAndPostImages: false));
        var governed = StoreAs(AiToolPolicy, (ApprovalMode, "Required"));
        var measurements = new List<string>();
        using var listener = ListenToRefusals(measurements);

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ClientSession(),
            [Update(orphanType, governed.RtId, ApprovalMode, "Auto")]), governed.RtId);

        AssertNotFound(answer);
        AssertNotWritten(governed.RtId);
        Assert.Contains($"{StoredTypeWriteRefusals.Paths.WriteFunnel}/{StoredTypeWriteRefusals.Reasons.AnotherType}",
            measurements);
    }

    [Fact]
    public async Task FunnelReplaceNamedAsAConcreteBase_OfAStoredDerivedType_AnswersLikeMissingAndIsNotWritten()
    {
        // AB#10499 (Tyr, PR #411 review 2, medium 2b): a replace writes the whole record as the named type, so naming
        // the concrete base SftpConfiguration must not turn a stored SealedSftpConfiguration into a base record. The
        // agent host channel passes writeAccess of both types, so the answer comes from the stored-type step.
        var sealedRecord = StoreAs(SealedSftpConfiguration, (Text, "keep"));

        var answer = await AnswerOfAsync(() => ApplyAsync(NoPolicyRepository(), ChannelSession(),
        [
            EntityUpdateInfo<RtEntity>.CreateReplace(new RtEntityId(Rt(SftpConfiguration), sealedRecord.RtId),
                Payload(SftpConfiguration, sealedRecord.RtId, Text, "replaced"))
        ]), sealedRecord.RtId);

        AssertNotFound(answer);
        AssertNotWritten(sealedRecord.RtId);
    }

    [Fact]
    public async Task FunnelReplaceNamedAsTheStoredType_StillReplaces()
    {
        // The control: a replace that names exactly the stored type passes the stored-type step.
        var sealedRecord = StoreAs(SealedSftpConfiguration, (Text, "keep"));

        await ApplyAsync(NoPolicyRepository(), ChannelSession(),
        [
            EntityUpdateInfo<RtEntity>.CreateReplace(new RtEntityId(Rt(SealedSftpConfiguration), sealedRecord.RtId),
                Payload(SealedSftpConfiguration, sealedRecord.RtId, Text, "replaced"))
        ]);

        A.CallTo(() => Collection.ReplaceManyAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntity>>.That.Matches(entities => entities.Any(e => e.RtId == sealedRecord.RtId))))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(BulkInsertStrategies.InsertOnly)]
    [InlineData(BulkInsertStrategies.Upsert)]
    public async Task FunnelBulkModeInsertUnderTheSiblingWithAGuardedRtId_IsRefused_AndNothingIsWritten(
        BulkInsertStrategies strategy)
    {
        // AB#10499 (Tyr, PR #411 review 2, medium 4): a bulk-mode insert replaces an archived record under the rtId
        // (InsertOnly) or any record (Upsert), so an insert-only change set named as the sibling must not reach the
        // stored Mandate. A plain insert never overwrites (duplicate key; engine-mongodb integration test).
        var governed = StoreAs(Mandate, (ToolPattern, "get_available_models"));
        var repository = NoPolicyRepository();

        var answer = await AnswerOfAsync(() => repository.ApplyChangesGuardedAsync(ClientSession(), Model.Cache,
            [EntityUpdateInfo<RtEntity>.CreateInsert(Payload(MqttConfiguration, governed.RtId, ToolPattern, "get_*"))],
            [], BulkRtMutationOptions.Default with { UseBulkMode = true, BulkInsertStrategy = strategy }),
            governed.RtId);

        AssertNotFound(answer);
        A.CallTo(() => Collection.BulkImportAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._,
            A<BulkOperationOptions>._)).MustNotHaveHappened();
        A.CallTo(() => Collection.InsertManyAsync(A<IOctoSession>._, A<IEnumerable<RtEntity>>._))
            .MustNotHaveHappened();
        Assert.Equal("get_available_models", StoredEntities[governed.RtId].GetAttributeValueOrDefault(ToolPattern));
    }

    [Fact]
    public async Task FunnelBulkModeInsertOfANewRtId_IsWritten()
    {
        // The control: an rtId that is stored nowhere is inserted.
        var rtId = OctoObjectId.GenerateNewId();

        await NoPolicyRepository().ApplyChangesGuardedAsync(ClientSession(), Model.Cache,
            [EntityUpdateInfo<RtEntity>.CreateInsert(Payload(MqttConfiguration, rtId, ToolPattern, "get_*"))], [],
            BulkRtMutationOptions.Default with { UseBulkMode = true, BulkInsertStrategy = BulkInsertStrategies.Upsert });

        A.CallTo(() => Collection.BulkImportAsync(A<IOctoSession>._,
                A<IEnumerable<RtEntity>>.That.Matches(entities => entities.Any(e => e.RtId == rtId)),
                A<BulkOperationOptions>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(MqttWriterRole)]
    [InlineData("AiWriter")]
    [InlineData("UnrelatedRole")]
    public async Task DefaultWriterRuleEnforce_NamingAConcreteBase_NeverAdmitsACallerTheStoredDerivedTypeRefuses(
        string? role)
    {
        // AB#10499 (Tyr, PR #411 review 2, medium 2a): the funnel accepts a stored record of a type derived from the
        // named one, so naming a concrete base must never admit a caller whom the default writer rule refuses for the
        // stored (derived) type. FtpConfiguration (System.Communication, writer MqttWriter, no writeAccess) has a
        // derived type in System.Ai (writer AiWriter). A derived type's writer set is the union of its own model's and
        // its base models' sets (RtDefaultWritePolicy.WriterRolesOf), so it can only be wider than the base's; the rule
        // also judges every derived type of a named base (DefaultWriteGuard.FindRefusedType). For every role: refused
        // under the derived name implies refused under the base name, and nothing is written then.
        const string ftp = "System.Communication/FtpConfiguration";
        const string aiFtp = "System.Ai/AiFtpConfiguration";
        RegisterABaseWithADerivedType(ftp, aiFtp);
        var policy = new RtDefaultWritePolicy(RtDefaultWriteMode.Enforce, [],
            new Dictionary<string, IReadOnlyList<string>>
                { ["System.Communication"] = [MqttWriterRole], ["System.Ai"] = ["AiWriter"] });
        var roles = role == null ? Array.Empty<string>() : [role];

        async Task<bool> IsRefusedAsync(string namedType)
        {
            var derivedRecord = StoreAs(aiFtp, (Text, "keep"));
            var exception = await Record.ExceptionAsync(() => ApplyAsync(NoPolicyRepository(policy),
                ClientSession(roles), [Update(namedType, derivedRecord.RtId, Text, "changed")]));
            if (exception == null)
            {
                return false;
            }

            var refused = Assert.IsType<RuntimeRepositoryException>(exception);
            Assert.Contains(refused.OperationResult!.Messages, m => m.MessageNumber == 178);
            AssertNotWritten(derivedRecord.RtId);
            return true;
        }

        var refusedUnderTheDerivedName = await IsRefusedAsync(aiFtp);
        var refusedUnderTheBaseName = await IsRefusedAsync(ftp);

        Assert.True(!refusedUnderTheDerivedName || refusedUnderTheBaseName,
            $"role {role ?? "none"}: refused as {aiFtp} but admitted as its base {ftp}");
        // The cases the rule must refuse through the base, spelled out.
        Assert.Equal(role is null or "UnrelatedRole" or "AiWriter", refusedUnderTheBaseName);
    }

    private void RegisterABaseWithADerivedType(string baseType, string derivedType)
    {
        var text = Attribute(baseType, Text, AttributeValueTypesDto.String);
        var attributes = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph> { [text.CkAttributeId] = text };
        RegisterGraph(new CkTypeGraph(Ck(baseType), isAbstract: false, isFinal: false, isCollectionRoot: false,
            baseTypes: [new CkGraphTypeInheritance(Ck(baseType), Ck(ConfigurationRoot), 0)],
            derivedFromCkTypeId: Ck(ConfigurationRoot), definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: [new CkGraphTypeInheritance(Ck(derivedType), Ck(baseType), 0)],
            definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: baseType,
            enableChangeStreamPreAndPostImages: false));
        RegisterGraph(new CkTypeGraph(Ck(derivedType), isAbstract: false, isFinal: true, isCollectionRoot: false,
            baseTypes:
            [
                new CkGraphTypeInheritance(Ck(derivedType), Ck(baseType), 0),
                new CkGraphTypeInheritance(Ck(derivedType), Ck(ConfigurationRoot), 1)
            ],
            derivedFromCkTypeId: Ck(baseType), definingCollectionRootCkTypeId: Ck(ConfigurationRoot),
            derivedTypes: [], definedAttributes: [], allAttributes: attributes, indexes: [],
            associations: new CkGraphDirectedAssociations([]), description: derivedType,
            enableChangeStreamPreAndPostImages: false));
    }

    private static MeterListener ListenToRefusals(List<string> measurements)
    {
        var listener = new MeterListener();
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
            var path = tagArray.Single(t => t.Key == "path").Value;
            var reason = tagArray.Single(t => t.Key == "reason").Value;
            lock (measurements)
            {
                measurements.Add($"{path}/{reason}");
            }
        });
        listener.Start();
        return listener;
    }
}
