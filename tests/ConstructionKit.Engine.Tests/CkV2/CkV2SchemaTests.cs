using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Engine.Serialization;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.SemVer;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.CkV2;

/// <summary>
///     CK v2 Phase 0 (AB#5667 / AB#5668 / AB#5669): the wire side of <c>ckLanguage</c>, <c>interfaces</c>,
///     <c>implements</c>, attribute <c>access</c> and <c>methods</c>. The element schemas keep
///     <c>additionalProperties: false</c>, so every key must be listed or it is a hard parse failure.
/// </summary>
public class CkV2SchemaTests
{
    private static readonly UTF8Encoding NoBomUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    private const string ElementsHeader =
        "\"$schema\": \"https://schemas.meshmakers.cloud/construction-kit-elements.schema.json\"\n";

    private const string KitchenSinkElementsYaml = ElementsHeader + """
        interfaces:
          - interfaceId: Named-1
            description: Anything with a name
            attributes:
              - id: ${System}/Name
                name: Name
              - id: ${System}/Description
                name: Description
                isOptional: true
        types:
          - typeId: User
            derivedFromCkTypeId: ${System}/Entity
            implements:
              - ${this}/Named-1
            attributes:
              - id: ${System}/Name
                name: Name
              - id: ${this}/PasswordHash
                name: PasswordHash
                isOptional: true
                access: Hidden
              - id: ${this}/Login
                name: Login
                access: ReadOnly
              - id: ${this}/Status
                name: Status
                access: MethodOnly
              - id: ${this}/Comment
                name: Comment
                access: ReadWrite
            methods:
              - methodId: ChangePassword-1
                kind: Instance
                description: Changes the password
                parameters:
                  - { name: currentPassword, valueType: String, isOptional: true, sensitive: true }
                  - { name: newPassword, valueType: String, sensitive: true, description: The new password }
                  - name: mode
                    valueType: Enum
                    valueCkEnumId: ${this}/Mode
                  - name: address
                    valueType: Record
                    valueCkRecordId: ${this}/Address
                result:
                  valueType: Record
                  valueCkRecordId: ${this}/Address
                  sensitive: true
                errors:
                  - code: PASSWORD_POLICY_VIOLATION
                    description: The password violates the policy
                  - code: USER_LOCKED_OUT
                authorization:
                  roles: [ UserManagement ]
                  allowSelf: true
                  scopes: [ extra ]
                execution:
                  timeoutSeconds: 15
                  idempotent: false
                  mode: async
              - methodId: Unlock-1
              - methodId: CreateMany-2
                kind: Static
                replacesGenericCreate: true
                execution:
                  timeoutSeconds: 90
                  handler: pipeline
              - methodId: Describe-1
                authorization:
                  roles: [ Reader ]
                  dataAccess: Read
                  allowParentTenantAdministration: true
        records:
          - recordId: Address
            attributes:
              - id: ${this}/Street
                name: Street
                access: Hidden
        associationRoles:
          - id: Owns
            inboundName: OwnedBy
            outboundName: Owns
            inboundMultiplicity: N
            outboundMultiplicity: N
            attributes:
              - id: ${this}/Since
                name: Since
                access: ReadOnly
        """;

    private static Stream ToStream(string text) => new MemoryStream(Encoding.UTF8.GetBytes(text));

    private static bool ValidateElements(string yaml, out OperationResult operationResult)
    {
        operationResult = new OperationResult();
        return new CkSchemaValidator().ValidateElementsInYaml(ToStream(yaml), "inline.yaml", operationResult);
    }

    [Fact]
    public async Task Elements_KitchenSink_ParsesEveryNewKey()
    {
        var serializer = new CkYamlSerializer(new CkSchemaValidator());
        var operationResult = new OperationResult();
        var elements = await serializer.DeserializeElementsAsync(ToStream(KitchenSinkElementsYaml), "inline.yaml",
            operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));

        var ckInterface = Assert.Single(elements.Interfaces!);
        Assert.Equal(new CkInterfaceId("Named", 1), ckInterface.InterfaceId);
        Assert.Equal("Anything with a name", ckInterface.Description);
        Assert.Equal(2, ckInterface.Attributes.Count);
        Assert.Equal("${System}", ckInterface.Attributes[0].CkAttributeId.ModelId.Name);
        Assert.Equal("Name", ckInterface.Attributes[0].CkAttributeId.ElementId.Name);
        Assert.Equal("Name", ckInterface.Attributes[0].AttributeName);
        Assert.False(ckInterface.Attributes[0].IsOptional);
        Assert.True(ckInterface.Attributes[1].IsOptional);

        var user = Assert.Single(elements.Types!);
        Assert.Equal("Named-1", Assert.Single(user.Implements!).ElementId.FullName);

        var access = user.Attributes!.ToDictionary(a => a.AttributeName, a => a.Access);
        Assert.Null(access["Name"]);
        Assert.Equal(CkAttributeAccessDto.Hidden, access["PasswordHash"]);
        Assert.Equal(CkAttributeAccessDto.ReadOnly, access["Login"]);
        Assert.Equal(CkAttributeAccessDto.MethodOnly, access["Status"]);
        Assert.Equal(CkAttributeAccessDto.ReadWrite, access["Comment"]);
        Assert.Equal(CkAttributeAccessDto.Hidden, elements.Records!.Single().Attributes!.Single().Access);
        Assert.Equal(CkAttributeAccessDto.ReadOnly, elements.AssociationRoles!.Single().Attributes!.Single().Access);

        Assert.Equal(4, user.Methods!.Count);
        var changePassword = user.Methods[0];
        Assert.Equal("ChangePassword-1", changePassword.MethodId);
        Assert.Equal(CkMethodKindDto.Instance, changePassword.Kind);
        Assert.Equal(4, changePassword.Parameters!.Count);
        Assert.True(changePassword.Parameters[0].Sensitive);
        Assert.True(changePassword.Parameters[0].IsOptional);
        Assert.Equal("The new password", changePassword.Parameters[1].Description);
        Assert.Equal(AttributeValueTypesDto.Enum, changePassword.Parameters[2].ValueType);
        Assert.NotNull(changePassword.Parameters[2].ValueCkEnumId);
        Assert.NotNull(changePassword.Parameters[3].ValueCkRecordId);
        Assert.Equal(AttributeValueTypesDto.Record, changePassword.Result!.ValueType);
        // AB#7006: the marker is read as authored; an omitted key is false.
        Assert.True(changePassword.Result.Sensitive);
        Assert.False(new CkMethodResultDto().Sensitive);
        Assert.Equal(["PASSWORD_POLICY_VIOLATION", "USER_LOCKED_OUT"], changePassword.Errors!.Select(e => e.Code));
        Assert.Equal(["UserManagement"], changePassword.Authorization!.Roles!);
        Assert.True(changePassword.Authorization.AllowSelf);
        Assert.Equal(["extra"], changePassword.Authorization.Scopes!);
        Assert.Equal(15, changePassword.Execution!.TimeoutSeconds);
        Assert.False(changePassword.Execution.Idempotent);

        var minimal = user.Methods[1];
        Assert.Equal(CkMethodKindDto.Instance, minimal.Kind);
        Assert.Null(minimal.Parameters);
        Assert.Null(minimal.Result);
        Assert.Null(minimal.Errors);
        Assert.Null(minimal.Authorization);
        Assert.Null(minimal.Execution);
        Assert.Equal(CkMethodKindDto.Static, user.Methods[2].Kind);
        // AB#6877: the handler kind is read as authored; an omitted key stays null (default 'service').
        Assert.Equal(CkMethodHandlers.Pipeline, user.Methods[2].Execution!.Handler);
        // AB#7024: the flag is read as authored; an omitted key is false.
        Assert.True(user.Methods[2].ReplacesGenericCreate);
        Assert.False(minimal.ReplacesGenericCreate);
        Assert.False(changePassword.ReplacesGenericCreate);
        Assert.Equal(90, user.Methods[2].Execution!.TimeoutSeconds);
        Assert.Null(changePassword.Execution.Handler);
        // AB#7036: the data access is read as authored; an omitted key stays null (effective Write).
        Assert.Equal(CkMethodDataAccessDto.Read, user.Methods[3].Authorization!.DataAccess);
        Assert.Null(changePassword.Authorization.DataAccess);
        Assert.Equal(CkMethodDataAccessDto.Read, CkMethodAuthorization.Resolve(user.Methods[3].Authorization));
        Assert.Equal(CkMethodDataAccessDto.Write, CkMethodAuthorization.Resolve(changePassword.Authorization));
        Assert.Equal(CkMethodDataAccessDto.Write, CkMethodAuthorization.Resolve(minimal.Authorization));
        Assert.Equal(CkMethodHandlers.Service, CkMethodHandlers.Effective(changePassword.Execution.Handler));
        // AB#6925: the mode is read as authored; an omitted key stays null (default 'sync').
        Assert.Equal(CkMethodModes.Async, changePassword.Execution.Mode);
        Assert.Null(user.Methods[2].Execution!.Mode);
        Assert.Equal(CkMethodModes.Sync, CkMethodModes.Effective(user.Methods[2].Execution!.Mode));
        // The caller keys are read as authored; an omitted key is false.
        Assert.True(user.Methods[3].Authorization!.AllowParentTenantAdministration);
        Assert.False(user.Methods[3].Authorization!.AnyTenantCaller);
        Assert.False(changePassword.Authorization.AllowParentTenantAdministration);
        Assert.False(changePassword.Authorization.AnyTenantCaller);
    }

    [Theory]
    [InlineData("types:\n  - typeId: A\n    attributes:\n      - id: ${this}/X\n        name: X\n        access: Secret\n", "unknown access value")]
    [InlineData("types:\n  - typeId: A\n    implements: [ Named-1 ]\n", "implements without model part")]
    [InlineData("types:\n  - typeId: A\n    implements:\n      - ${this}/Named-1\n      - ${this}/Named-1\n", "duplicate implements")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do\n", "method id without version")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: do-1\n", "method id not PascalCase")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        kind: Async\n", "unknown method kind")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        mode: Sync\n", "unknown method key")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        parameters:\n          - { name: Value, valueType: String }\n", "parameter name not camelCase")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        parameters:\n          - { name: value, valueType: Binary }\n", "unsupported parameter value type")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        parameters:\n          - { name: value }\n", "parameter without value type")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        result: { valueType: RecordArray }\n", "unsupported result value type")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        errors:\n          - code: lower_case\n", "error code not UPPER_SNAKE_CASE")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        authorization: { anyone: true }\n", "unknown authorization key")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        execution: { timeoutSeconds: 0 }\n", "timeout below minimum")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        execution: { timeoutSeconds: 301 }\n", "timeout above maximum")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        execution: { handler: 3 }\n", "handler is a string")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        execution: { mode: 3 }\n", "mode is a string")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        replacesGenericCreate: yes please\n", "replacesGenericCreate is a boolean")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        authorization: { dataAccess: Delete }\n", "unknown dataAccess value")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        authorization: { dataAccess: read }\n", "dataAccess is PascalCase")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        authorization: { dataAccess: true }\n", "dataAccess is a string")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        result: { valueType: String, sensitive: yes please }\n", "result sensitive is a boolean")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        result: { sensitive: true }\n", "sensitive result without a value type")]
    [InlineData("types:\n  - typeId: A\n    methods:\n      - methodId: Do-1\n        sensitive: true\n", "sensitive on a method without result")]
    [InlineData("interfaces:\n  - interfaceId: Named\n    attributes:\n      - id: ${System}/Name\n        name: Name\n", "interface id without version")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    extends: []\n", "empty extends")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    extends:\n      - Base-1\n", "extends without model part")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    associations:\n      - id: ${System}/ParentChild\n        targetCkTypeId: ${System}/Entity\n        multiplicity: Many\n", "unknown interface association multiplicity")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    associations:\n      - id: ${System}/ParentChild\n        targetCkTypeId: ${System}/Entity\n        inboundName: Parent\n", "unknown interface association key")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    associations:\n      - targetCkTypeId: ${System}/Entity\n", "interface association without role")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    methods:\n      - methodId: Do\n", "interface method id without version")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    deprecated: yes please\n", "deprecated is a boolean")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    attributes:\n      - id: ${System}/Name\n        name: Name\n        access: Hidden\n", "unknown interface member key")]
    [InlineData("interfaces:\n  - interfaceId: Named-1\n    attributes:\n      - id: ${System}/Name\n", "interface member without name")]
    public void Elements_InvalidCkV2Keys_FailSchemaValidation(string body, string reason)
    {
        var isValid = ValidateElements(ElementsHeader + body, out var operationResult);

        Assert.False(isValid, reason);
        Assert.True(operationResult.HasErrors, reason);
    }

    private const string ModifiersElementsYaml = ElementsHeader + """
        attributes:
          - id: Secret
            valueType: String
            visibility: Internal
          - id: Label
            valueType: String
            visibility: Public
        enums:
          - enumId: Mode
            visibility: Internal
            values:
              - { key: 0, name: Active }
        interfaces:
          - interfaceId: Named-1
            visibility: Internal
            attributes:
              - id: ${System}/Name
                name: Name
        types:
          - typeId: Sealed
            derivedFromCkTypeId: ${System}/Entity
            visibility: Internal
            derivable: Model
            methods:
              - methodId: Do-1
                visibility: Internal
          - typeId: Open
            derivedFromCkTypeId: ${System}/Entity
            derivable: Any
        records:
          - recordId: Address
            visibility: Internal
            derivable: Any
        associationRoles:
          - id: Owns
            inboundName: OwnedBy
            outboundName: Owns
            inboundMultiplicity: N
            outboundMultiplicity: N
            visibility: Internal
        """;

    [Fact]
    public async Task Elements_VisibilityAndDerivable_ParseOnEveryElementKind()
    {
        // F1.1-S4 (AB#5907)
        Assert.True(ValidateElements(ModifiersElementsYaml, out var validation),
            string.Join("; ", validation.Messages));
        var operationResult = new OperationResult();
        var elements = await new CkYamlSerializer(new CkSchemaValidator())
            .DeserializeElementsAsync(ToStream(ModifiersElementsYaml), "inline.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));

        Assert.Equal([CkVisibilityDto.Internal, CkVisibilityDto.Public], elements.Attributes!.Select(a => a.Visibility));
        Assert.Equal(CkVisibilityDto.Internal, elements.Enums!.Single().Visibility);
        Assert.Equal(CkVisibilityDto.Internal, elements.Interfaces!.Single().Visibility);
        var sealedType = elements.Types!.Single(t => t.TypeId.Name == "Sealed");
        Assert.Equal(CkVisibilityDto.Internal, sealedType.Visibility);
        Assert.Equal(CkDerivableDto.Model, sealedType.Derivable);
        Assert.Equal(CkVisibilityDto.Internal, sealedType.Methods!.Single().Visibility);
        var openType = elements.Types!.Single(t => t.TypeId.Name == "Open");
        Assert.Null(openType.Visibility);
        Assert.Equal(CkDerivableDto.Any, openType.Derivable);
        Assert.Equal(CkVisibilityDto.Internal, elements.Records!.Single().Visibility);
        Assert.Equal(CkDerivableDto.Any, elements.Records!.Single().Derivable);
        Assert.Equal(CkVisibilityDto.Internal, elements.AssociationRoles!.Single().Visibility);
    }

    private const string InterfaceCompletionElementsYaml = ElementsHeader + """
        interfaces:
          - interfaceId: Named-1
            attributes:
              - id: ${System}/Name
                name: Name
          - interfaceId: Hierarchical-1
            extends:
              - ${this}/Named-1
            deprecated: true
            associations:
              - id: ${System}/ParentChild
                targetCkInterfaceId: ${this}/Hierarchical-1
                multiplicity: ZeroOrOne
                isOptional: true
              - id: ${System}/Related
                targetCkTypeId: ${System}/Entity
            methods:
              - methodId: Move-1
                parameters:
                  - { name: target, valueType: String }
        types:
          - typeId: Node
            derivedFromCkTypeId: ${System}/Entity
            associations:
              - id: ${System}/ParentChild
                targetCkTypeId: ${System}/Entity
                targetCkInterfaceId: ${this}/Hierarchical-1
        """;

    [Fact]
    public async Task Elements_InterfaceCompletion_Parses()
    {
        // F1.1-S5 (AB#5908)
        Assert.True(ValidateElements(InterfaceCompletionElementsYaml, out var validation),
            string.Join("; ", validation.Messages));
        var operationResult = new OperationResult();
        var elements = await new CkYamlSerializer(new CkSchemaValidator())
            .DeserializeElementsAsync(ToStream(InterfaceCompletionElementsYaml), "inline.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));

        var hierarchical = elements.Interfaces!.Single(i => i.InterfaceId.Name == "Hierarchical");
        Assert.Empty(hierarchical.Attributes);
        Assert.Equal("Named-1", Assert.Single(hierarchical.Extends!).ElementId.FullName);
        Assert.True(hierarchical.Deprecated);
        Assert.Equal(2, hierarchical.Associations!.Count);
        Assert.Equal("Hierarchical-1", hierarchical.Associations[0].TargetCkInterfaceId!.ElementId.FullName);
        Assert.Null(hierarchical.Associations[0].TargetCkTypeId);
        Assert.Equal(MultiplicitiesDto.ZeroOrOne, hierarchical.Associations[0].Multiplicity);
        Assert.True(hierarchical.Associations[0].IsOptional);
        Assert.NotNull(hierarchical.Associations[1].TargetCkTypeId);
        Assert.Null(hierarchical.Associations[1].Multiplicity);
        Assert.Equal("Move-1", Assert.Single(hierarchical.Methods!).MethodId);
        Assert.Null(elements.Interfaces!.Single(i => i.InterfaceId.Name == "Named").Deprecated);
        Assert.Equal("Hierarchical-1",
            elements.Types!.Single().Associations!.Single().TargetCkInterfaceId!.ElementId.FullName);
    }

    [Fact]
    public async Task CompiledModel_InterfaceCompletion_RoundTripsThroughYamlAndJson()
    {
        var model = CkV2TestModels.CreateModel();
        var serialized = model.Interfaces!.Single();
        model.Interfaces!.Add(new CkInterfaceDto
        {
            InterfaceId = "Extended-1", Extends = [$"{CkV2TestModels.ModelName}/Serialized-1"], Deprecated = true,
            Associations =
            [
                new CkInterfaceAssociationDto
                {
                    CkRoleId = $"{CkV2TestModels.ModelName}/Parent", TargetCkInterfaceId = $"{CkV2TestModels.ModelName}/Serialized-1",
                    Multiplicity = MultiplicitiesDto.N
                }
            ],
            Methods = [new CkMethodDto { MethodId = "Ping-1" }]
        });
        SemVerTestModels.GetMachine(model).Associations![0].TargetCkInterfaceId = $"{CkV2TestModels.ModelName}/Serialized-1";

        var yaml = await SerializeYamlAsync(model);
        var validation = new OperationResult();
        Assert.True(new CkSchemaValidator().ValidateCompiledModelInYaml(ToStream(yaml), "inline.yaml", validation),
            string.Join("; ", validation.Messages) + "\n" + yaml);
        var json = await SerializeJsonAsync(model);
        Assert.Contains("\"deprecated\": true", json);
        Assert.Contains("\"targetCkInterfaceId\"", json);
        Assert.DoesNotContain("\"deprecated\": null", json);

        var operationResult = new OperationResult();
        foreach (var roundTripped in new[]
                 {
                     new CkYamlSerializer(new CkSchemaValidator()).DeserializeCompiledModelRoot(yaml, "inline.yaml", operationResult),
                     new CkJsonSerializer().DeserializeCompiledModelRoot(json, "inline.json", operationResult)
                 })
        {
            Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
            var extended = roundTripped.Interfaces!.Single(i => i.InterfaceId.FullName == "Extended-1");
            Assert.Empty(extended.Attributes);
            Assert.Equal("Serialized-1", Assert.Single(extended.Extends!).ElementId.FullName);
            Assert.True(extended.Deprecated);
            Assert.Equal(MultiplicitiesDto.N, Assert.Single(extended.Associations!).Multiplicity);
            Assert.Equal("Serialized-1", extended.Associations![0].TargetCkInterfaceId!.ElementId.FullName);
            Assert.Equal("Ping-1", Assert.Single(extended.Methods!).MethodId);
            Assert.Null(roundTripped.Interfaces!.Single(i => i.InterfaceId.FullName == serialized.InterfaceId.FullName).Extends);
            Assert.Equal("Serialized-1",
                SemVerTestModels.GetMachine(roundTripped).Associations![0].TargetCkInterfaceId!.ElementId.FullName);
        }
    }

    [Theory]
    [InlineData("types:\n  - typeId: A\n    visibility: Private\n", "unknown type visibility")]
    [InlineData("types:\n  - typeId: A\n    visibility: internal\n", "visibility is PascalCase")]
    [InlineData("types:\n  - typeId: A\n    derivable: None\n", "unknown derivable value")]
    [InlineData("enums:\n  - enumId: E\n    derivable: Any\n", "derivable is not an enum key")]
    [InlineData("attributes:\n  - id: X\n    valueType: String\n    derivable: Any\n", "derivable is not an attribute key")]
    [InlineData("types:\n  - typeId: A\n    attributes:\n      - id: ${this}/X\n        name: X\n        visibility: Internal\n", "visibility is not an attribute-assignment key")]
    [InlineData("records:\n  - recordId: R\n    visibility: Protected\n", "unknown record visibility")]
    public void Elements_InvalidModifiers_FailSchemaValidation(string body, string reason)
    {
        var isValid = ValidateElements(ElementsHeader + body, out var operationResult);

        Assert.False(isValid, reason);
        Assert.True(operationResult.HasErrors, reason);
    }

    [Fact]
    public async Task CompiledModel_Modifiers_RoundTripThroughYamlAndJson()
    {
        var model = CkV2TestModels.CreateModel();
        var type = model.Types![0];
        type.Visibility = CkVisibilityDto.Internal;
        type.Derivable = CkDerivableDto.Model;
        model.Records![0].Visibility = CkVisibilityDto.Internal;
        model.Enums![0].Visibility = CkVisibilityDto.Internal;
        model.Attributes![0].Visibility = CkVisibilityDto.Internal;
        model.AssociationRoles![0].Visibility = CkVisibilityDto.Internal;
        model.Interfaces![0].Visibility = CkVisibilityDto.Internal;

        var yaml = await SerializeYamlAsync(model);
        var validation = new OperationResult();
        Assert.True(new CkSchemaValidator().ValidateCompiledModelInYaml(ToStream(yaml), "inline.yaml", validation),
            string.Join("; ", validation.Messages) + "\n" + yaml);
        var json = await SerializeJsonAsync(model);
        Assert.Contains("\"visibility\": \"Internal\"", json);
        Assert.Contains("\"derivable\": \"Model\"", json);

        var operationResult = new OperationResult();
        foreach (var roundTripped in new[]
                 {
                     new CkYamlSerializer(new CkSchemaValidator()).DeserializeCompiledModelRoot(yaml, "inline.yaml", operationResult),
                     new CkJsonSerializer().DeserializeCompiledModelRoot(json, "inline.json", operationResult)
                 })
        {
            Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.Types![0].Visibility);
            Assert.Equal(CkDerivableDto.Model, roundTripped.Types![0].Derivable);
            Assert.Equal(model.Types!.Skip(1).Select(t => t.Derivable), roundTripped.Types!.Skip(1).Select(t => t.Derivable));
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.Records![0].Visibility);
            Assert.Equal(model.Records![0].Derivable, roundTripped.Records![0].Derivable);
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.Enums![0].Visibility);
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.Attributes![0].Visibility);
            Assert.Null(roundTripped.Attributes![1].Visibility);
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.AssociationRoles![0].Visibility);
            Assert.Equal(CkVisibilityDto.Internal, roundTripped.Interfaces![0].Visibility);
        }
    }

    [Fact]
    public void Elements_KitchenSink_PassesSchemaValidation()
    {
        var isValid = ValidateElements(KitchenSinkElementsYaml, out var operationResult);

        Assert.True(isValid, string.Join("; ", operationResult.Messages));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Meta_CkLanguage_Parses(int ckLanguage)
    {
        var yaml = $"""
                    "$schema": "https://schemas.meshmakers.cloud/construction-kit-meta.schema.json"
                    modelId: Spike-1.0.0
                    ckLanguage: {ckLanguage}
                    dependencies:
                      - System-[2.5,3.0)
                    """;
        var operationResult = new OperationResult();
        var meta = await new CkYamlSerializer(new CkSchemaValidator()).DeserializeMetaAsync(ToStream(yaml), "ckModel.yaml",
            operationResult);

        Assert.False(operationResult.HasErrors);
        Assert.Equal(ckLanguage, meta.CkLanguage);
        Assert.Equal(ckLanguage, meta.EffectiveCkLanguage);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("0")]
    [InlineData("two")]
    public void Meta_CkLanguage_OutOfRange_FailsSchemaValidation(string ckLanguage)
    {
        var yaml = $"""
                    "$schema": "https://schemas.meshmakers.cloud/construction-kit-meta.schema.json"
                    modelId: Spike-1.0.0
                    ckLanguage: {ckLanguage}
                    """;
        var operationResult = new OperationResult();

        Assert.False(new CkSchemaValidator().ValidateMetaInYaml(ToStream(yaml), "ckModel.yaml", operationResult));
    }

    [Fact]
    public async Task Meta_WithoutCkLanguage_IsLanguage1()
    {
        var yaml = """
                   "$schema": "https://schemas.meshmakers.cloud/construction-kit-meta.schema.json"
                   modelId: Legacy-1.0.0
                   """;
        var meta = await new CkYamlSerializer(new CkSchemaValidator()).DeserializeMetaAsync(ToStream(yaml), "ckModel.yaml",
            new OperationResult());

        Assert.Null(meta.CkLanguage);
        Assert.Equal(1, meta.EffectiveCkLanguage);
    }

    [Fact]
    public async Task CompiledModel_Yaml_RoundTripsEveryCkV2Member()
    {
        var model = CkV2TestModels.CreateModel();
        var serializer = new CkYamlSerializer(new CkSchemaValidator());

        var yaml = await SerializeYamlAsync(model);
        var operationResult = new OperationResult();
        Assert.True(new CkSchemaValidator().ValidateCompiledModelInYaml(ToStream(yaml), "inline.yaml", operationResult),
            string.Join("; ", operationResult.Messages) + "\n" + yaml);
        operationResult = new OperationResult();
        var roundTripped = serializer.DeserializeCompiledModelRoot(yaml, "inline.yaml", operationResult);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        AssertCkV2MembersEqual(model, roundTripped);
    }

    [Fact]
    public async Task CompiledModel_Json_RoundTripsEveryCkV2MemberThroughSchemaValidation()
    {
        var model = CkV2TestModels.CreateModel();
        var serializer = new CkJsonSerializer();

        var json = await SerializeJsonAsync(model);
        Assert.Contains("\"ckLanguage\": 2", json);
        Assert.Contains("\"access\": \"Hidden\"", json);
        Assert.Contains("\"implements\": [", json);
        Assert.Contains("\"TestModel/Serialized-1\"", json.Replace("TestModel-1.0.0", "TestModel"));

        var operationResult = new OperationResult();
        var roundTripped = serializer.DeserializeCompiledModelRoot(json, "inline.json", operationResult);

        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        AssertCkV2MembersEqual(model, roundTripped);
    }

    [Fact]
    public async Task CompiledModel_HigherCkLanguage_IsNotASchemaError()
    {
        // A future engine may write ckLanguage 3. The compiled schema accepts it so the reader can report the
        // dedicated message 91 (CkLanguageNotSupported) instead of an opaque schema violation.
        var model = SemVerTestModels.CreateModel();
        model.CkLanguage = 3;
        var json = await SerializeJsonAsync(model);

        var operationResult = new OperationResult();
        var roundTripped = new CkJsonSerializer().DeserializeCompiledModelRoot(json, "inline.json", operationResult);

        Assert.False(operationResult.HasErrors);
        Assert.Equal(3, roundTripped.CkLanguage);
    }

    [Fact]
    public async Task CompiledModel_WithoutCkV2Members_EmitsNoCkV2Keys()
    {
        // Back-compat guard: a ckLanguage 1 model serializes byte-identical to before CK v2.
        var model = SemVerTestModels.CreateModel();

        var yaml = await SerializeYamlAsync(model);
        var json = await SerializeJsonAsync(model);

        foreach (var key in new[] { "ckLanguage", "interfaces", "implements", "methods", "access", "visibility", "derivable",
                     "extends", "deprecated", "targetCkInterfaceId" })
        {
            Assert.DoesNotContain(key, yaml);
            Assert.DoesNotContain($"\"{key}\"", json);
        }
    }

    private static void AssertCkV2MembersEqual(CkCompiledModelRoot expected, CkCompiledModelRoot actual)
    {
        Assert.Equal(expected.CkLanguage, actual.CkLanguage);

        var expectedInterface = Assert.Single(expected.Interfaces!);
        var actualInterface = Assert.Single(actual.Interfaces!);
        Assert.Equal(expectedInterface.InterfaceId, actualInterface.InterfaceId);
        Assert.Equal(expectedInterface.Description, actualInterface.Description);
        Assert.Equal(expectedInterface.Attributes.Select(a => (a.CkAttributeId, a.AttributeName, a.IsOptional)),
            actualInterface.Attributes.Select(a => (a.CkAttributeId, a.AttributeName, a.IsOptional)));

        var expectedType = SemVerTestModels.GetMachine(expected);
        var actualType = SemVerTestModels.GetMachine(actual);
        Assert.Equal(expectedType.Implements!, actualType.Implements!);
        Assert.Equal(expectedType.Attributes!.Select(a => a.Access), actualType.Attributes!.Select(a => a.Access));
        Assert.Equal(SemVerTestModels.GetRecord(expected).Attributes!.Select(a => a.Access),
            SemVerTestModels.GetRecord(actual).Attributes!.Select(a => a.Access));

        Assert.Equal(expectedType.Methods!.Count, actualType.Methods!.Count);
        for (var i = 0; i < expectedType.Methods.Count; i++)
        {
            CkV2Assert.MethodsEqual(expectedType.Methods[i], actualType.Methods[i]);
        }
    }

    private static async Task<string> SerializeYamlAsync(CkCompiledModelRoot model)
    {
        var serializer = new CkYamlSerializer(new CkSchemaValidator());
        using var stream = new MemoryStream();
        await using (var writer = new StreamWriter(stream, NoBomUtf8, leaveOpen: true))
        {
            await serializer.SerializeAsync(writer, model);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static async Task<string> SerializeJsonAsync(CkCompiledModelRoot model)
    {
        var serializer = new CkJsonSerializer();
        using var stream = new MemoryStream();
        await using (var writer = new StreamWriter(stream, NoBomUtf8, leaveOpen: true))
        {
            await serializer.SerializeAsync(writer, model);
            await writer.FlushAsync(TestContext.Current.CancellationToken);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// <summary>
///     Field-by-field comparison of CK v2 method definitions.
/// </summary>
internal static class CkV2Assert
{
    public static void MethodsEqual(CkMethodDto expected, CkMethodDto actual)
    {
        Assert.Equal(expected.MethodId, actual.MethodId);
        Assert.Equal(expected.Kind, actual.Kind);
        Assert.Equal(expected.Description, actual.Description);
        Assert.Equal(expected.Parameters?.Select(p => (p.Name, p.ValueType, p.ValueCkRecordId, p.ValueCkEnumId,
                p.IsOptional, p.Sensitive, p.Description)),
            actual.Parameters?.Select(p => (p.Name, p.ValueType, p.ValueCkRecordId, p.ValueCkEnumId, p.IsOptional,
                p.Sensitive, p.Description)));
        Assert.Equal(expected.Result?.ValueType, actual.Result?.ValueType);
        Assert.Equal(expected.Result?.ValueCkRecordId, actual.Result?.ValueCkRecordId);
        Assert.Equal(expected.Result?.ValueCkEnumId, actual.Result?.ValueCkEnumId);
        Assert.Equal(expected.Result?.Sensitive, actual.Result?.Sensitive);
        Assert.Equal(expected.Errors?.Select(e => (e.Code, e.Description)),
            actual.Errors?.Select(e => (e.Code, e.Description)));
        Assert.Equal(expected.Authorization?.Roles, actual.Authorization?.Roles);
        Assert.Equal(expected.Authorization?.AllowSelf, actual.Authorization?.AllowSelf);
        Assert.Equal(expected.Authorization?.Scopes, actual.Authorization?.Scopes);
        Assert.Equal(expected.Authorization?.DataAccess, actual.Authorization?.DataAccess);
        Assert.Equal(expected.Execution?.TimeoutSeconds, actual.Execution?.TimeoutSeconds);
        Assert.Equal(expected.Execution?.Idempotent, actual.Execution?.Idempotent);
        Assert.Equal(expected.Execution?.Handler, actual.Execution?.Handler);
        Assert.Equal(expected.Execution?.Mode, actual.Execution?.Mode);
        Assert.Equal(expected.ReplacesGenericCreate, actual.ReplacesGenericCreate);
    }
}
