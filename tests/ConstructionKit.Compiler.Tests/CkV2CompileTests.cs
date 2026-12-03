using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers.Catalog;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>
///     CK v2 Phase 0 end to end from YAML sources (AB#5667 / AB#5668 / AB#5669): the <c>interfaces/</c> folder,
///     variable expansion of <c>implements</c> and method references, the ckLanguage gate, the compiled output and
///     range retention of interface references (F0.2 composition).
/// </summary>
public sealed class CkV2CompileTests : IDisposable
{
    private readonly CkCompileFixture _fixture = new(s => s.AddDocumentationService());

    private readonly CkCompileFixture _rangeRetention =
        new(s => s.Configure<CkCompilerOptions>(o => o.RangeRetention = true));

    public void Dispose()
    {
        _fixture.Dispose();
        _rangeRetention.Dispose();
    }

    private static Dictionary<string, string> KitchenSinkFiles() => new()
    {
        ["attributes/attributes.yaml"] = """
            attributes:
              - id: Serial
                valueType: String
              - id: PasswordHash
                valueType: String
              - id: Street
                valueType: String
            """,
        ["records/address.yaml"] = """
            records:
              - recordId: Address
                attributes:
                  - id: ${this}/Street
                    name: Street
                    isOptional: true
                    access: Hidden
            """,
        ["enums/mode.yaml"] = """
            enums:
              - enumId: Mode
                values:
                  - key: 0
                    name: Change
                  - key: 1
                    name: Reset
            """,
        ["interfaces/named.yaml"] = """
            interfaces:
              - interfaceId: Named-1
                description: Anything with a name
                attributes:
                  - id: ${System}/Name
                    name: Name
              - interfaceId: Serialized-1
                attributes:
                  - id: ${this}/Serial
                    name: Serial
            """,
        ["types/types.yaml"] = """
            types:
              - typeId: Principal
                isAbstract: true
                derivedFromCkTypeId: ${System}/Entity
                implements:
                  - ${this}/Named-1
                attributes:
                  - id: ${System}/Name
                    name: Name
                    access: ReadOnly
                methods:
                  - methodId: ChangePassword-1
                    parameters:
                      - name: newPassword
                        valueType: String
                        sensitive: true
                      - name: mode
                        valueType: Enum
                        valueCkEnumId: ${this}/Mode
                    result:
                      valueType: Record
                      valueCkRecordId: ${this}/Address
                    errors:
                      - code: PASSWORD_POLICY_VIOLATION
                    authorization:
                      roles: [ UserManagement ]
                      allowSelf: true
                    execution:
                      timeoutSeconds: 15
              - typeId: Account
                derivedFromCkTypeId: ${this}/Principal
                implements:
                  - ${this}/Serialized-1
                attributes:
                  - id: ${this}/Serial
                    name: Serial
                  - id: ${this}/PasswordHash
                    name: PasswordHash
                    isOptional: true
                    access: Hidden
                methods:
                  - methodId: Unlock-1
            """
    };

    private async Task PublishSystemAsync(CkCompileFixture fixture)
    {
        // The fixture System assigns Name as optional on Entity; the Principal re-assignment would collide, so
        // the interface member Name is assigned on Principal from a System without that assignment.
        await fixture.CompileAndPublishAsync(fixture.WriteSource("system", "System-2.5.0", null,
            new Dictionary<string, string>
            {
                ["attributes/attributes.yaml"] = "attributes:\n  - id: Name\n    valueType: String\n",
                ["types/entity.yaml"] = "types:\n  - typeId: Entity\n    isAbstract: true\n"
            }));
    }

    [Fact]
    public async Task Compile_ckv2_kitchen_sink_ok()
    {
        await PublishSystemAsync(_fixture);

        var compiled = await _fixture.CompileAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));

        Assert.Equal(2, compiled.CkLanguage);
        Assert.Equal(["Named-1", "Serialized-1"], compiled.Interfaces!.Select(i => i.InterfaceId.FullName));
        Assert.Equal("System-2.5.0/Name-1",
            compiled.Interfaces![0].Attributes.Single().CkAttributeId.FullName);
        var principal = compiled.Types!.Single(t => t.TypeId.Name == "Principal");
        Assert.Equal("KitchenSink-1.0.0/Named-1", principal.Implements!.Single().FullName);
        var method = principal.Methods!.Single();
        Assert.Equal("KitchenSink-1.0.0/Mode-1", method.Parameters![1].ValueCkEnumId!.FullName);
        Assert.Equal("KitchenSink-1.0.0/Address-1", method.Result!.ValueCkRecordId!.FullName);
        Assert.Equal(CkAttributeAccessDto.ReadOnly, principal.Attributes!.Single().Access);
        Assert.Equal(CkAttributeAccessDto.Hidden, compiled.Records!.Single().Attributes!.Single().Access);

        // The compiled YAML validates against the compiled schema and reads back.
        var yaml = await ToYamlAsync(_fixture, compiled);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.Equal(2, readBack.CkLanguage);
        Assert.Equal(2, readBack.Interfaces!.Count);
        Assert.Equal("Unlock-1", readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single().MethodId);
    }

    [Fact]
    public async Task Compile_ckv2_kitchen_sink_GraphHasInheritedInterfacesAndMethods()
    {
        await PublishSystemAsync(_fixture);
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));

        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());

        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.Equal(["Named-1", "Serialized-1"],
            account.AllImplementedInterfaces.Select(i => i.ElementId.FullName).OrderBy(n => n));
        Assert.Equal(["ChangePassword-1", "Unlock-1"], account.AllMethods.Keys.OrderBy(k => k));
        Assert.Equal("KitchenSink/Principal.ChangePassword-1", account.AllMethods["ChangePassword-1"].QualifiedMethodId);
        Assert.Equal(CkAttributeAccessDto.Hidden, account.AllAttributesByName["PasswordHash"].Access);
        Assert.Equal(["Account", "Principal"],
            graph.Interfaces[new CkId<CkInterfaceId>("KitchenSink-1.0.0/Named-1")].ImplementingTypes
                .Select(t => t.ElementId.Name).OrderBy(n => n));
    }

    [Fact]
    public async Task Compile_ckv2_keys_without_ckLanguage2_fails_with_90()
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkFiles()), operationResult));

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 90);
        Assert.All(operationResult.Messages.Where(m => m.MessageLevel >= Contracts.Messages.MessageLevel.Error),
            m => Assert.Equal(90, m.MessageNumber));
    }

    [Theory]
    [InlineData("MethodOnly")]
    [InlineData("Hidden")]
    public async Task DerivedType_CannotTightenTheAccessOfAnInheritedAttribute_FailsWith12(string access)
    {
        // AB#10489 (Tyr, PR #411, low 4): the attribute access check of an update named as a base type judges the
        // base's view of an inherited attribute. That is sound only because a derived type cannot re-assign an
        // inherited attribute with a stricter access: the compiler refuses it (message 12), so the inherited attribute
        // keeps the base's access in every derived type.
        await PublishSystemAsync(_fixture);
        var files = KitchenSinkFiles();
        const string accountAttributes = "      - id: ${this}/Serial\n        name: Serial\n";
        Assert.Contains(accountAttributes, files["types/types.yaml"]);
        files["types/types.yaml"] = files["types/types.yaml"].Replace(accountAttributes,
            accountAttributes + $"      - id: ${{System}}/Name\n        name: Name\n        access: {access}\n");

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks-tighten", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                files, ckLanguage: 2), operationResult));

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 12);
    }

    private static Dictionary<string, string> KitchenSinkWithHandler(string execution)
    {
        var files = KitchenSinkFiles();
        files["types/types.yaml"] = files["types/types.yaml"].Replace("      - methodId: Unlock-1",
            "      - methodId: Unlock-1\n        execution:\n" + execution.TrimEnd('\n'));
        Assert.Contains("execution:\n" + execution.TrimEnd('\n'), files["types/types.yaml"]);
        return files;
    }

    [Fact]
    public async Task MethodHandler_Pipeline_ReachesCompiledOutputRoundTripGraphAndDocs_AndDefaultStaysByteIdentical()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model that does not use the key serializes without any 'handler' member.
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var plainYaml = await ToYamlAsync(_fixture, plain);
        Assert.DoesNotContain("handler", plainYaml);
        Assert.Null(plain.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single().Execution);
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.CkV2MinEngineVersion}", plainYaml);

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithHandler(
                "          timeoutSeconds: 120\n          handler: pipeline\n"), ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the value.
        var unlock = compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single();
        Assert.Equal(CkMethodHandlers.Pipeline, unlock.Execution!.Handler);
        Assert.Equal(120, unlock.Execution.TimeoutSeconds);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Contains("handler: pipeline", yaml);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.Equal(CkMethodHandlers.Pipeline,
            readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single().Execution!.Handler);

        // The resolved graph carries it; the methods of the other types keep the default.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.Equal(CkMethodHandlers.Pipeline, account.AllMethods["Unlock-1"].Handler);
        Assert.Null(account.AllMethods["ChangePassword-1"].Definition.Execution?.Handler);

        // Docs generator: non-default handler is listed, default methods are not marked.
        var docs = Path.Combine(_fixture.Root, "docs");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("| Unlock-1 (handler: pipeline) |", types);
        Assert.Contains("| ChangePassword-1 | Instance |", types);
    }

    [Theory]
    [InlineData("          handler: pipeline\n", "timeoutSeconds")]
    [InlineData("          timeoutSeconds: 30\n          handler: script\n", "unknown handler")]
    public async Task MethodHandler_Invalid_FailsWith131NamingTheMethod(string execution, string expectedText)
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithHandler(execution), ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages, m => m.MessageNumber == 131);
        Assert.Contains("Unlock-1", message.MessageText);
        Assert.Contains(expectedText, message.MessageText);
    }

    [Fact]
    public async Task MethodMode_Async_ReachesCompiledOutputRoundTripGraphAndDocs_AndDefaultStaysByteIdentical()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model that does not use the key serializes without any 'mode' member, and adding nothing changes
        // nothing: the plain model compiles to the same YAML as before the field existed (no 'mode', no 'execution').
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var plainYaml = await ToYamlAsync(_fixture, plain);
        Assert.DoesNotContain("mode:", plainYaml);
        Assert.Null(plain.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single().Execution);

        // async together with idempotent: true compiles (AB#7896: an idempotent async method skips the key store).
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithHandler(
                "          timeoutSeconds: 20\n          idempotent: true\n          mode: async\n"), ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the value.
        var unlock = compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single();
        Assert.Equal(CkMethodModes.Async, unlock.Execution!.Mode);
        Assert.True(unlock.Execution.Idempotent);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Contains("mode: async", yaml);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.Equal(CkMethodModes.Async,
            readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single().Execution!.Mode);

        // minEngineVersion is raised, so an engine that predates the field refuses the model (message 126) instead
        // of running the async method as sync.
        Assert.Equal(CkEngineVersion.ExecutionModeMinEngineVersion, compiled.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.ExecutionModeMinEngineVersion}", yaml);
        var refusal = new OperationResult();
        Assert.False(CkEngineVersion.CheckModel(compiled, "ks", refusal, new Version(3, 5, 40)));
        Assert.Equal(126, Assert.Single(refusal.Messages).MessageNumber);

        // The resolved graph carries it; the methods of the other types keep the default.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.True(account.AllMethods["Unlock-1"].IsAsync);
        Assert.Equal(CkMethodModes.Sync, account.AllMethods["ChangePassword-1"].Mode);

        // Docs generator: a non-default mode is listed, default methods are not marked.
        var docs = Path.Combine(_fixture.Root, "docs-mode");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("| Unlock-1 (mode: async) |", types);
        Assert.Contains("| ChangePassword-1 | Instance |", types);
    }

    // ── writeAccess (AB#8574) ───────────────────────────────────────────────────────

    private static Dictionary<string, string> KitchenSinkWithWriteAccess(string block)
    {
        var files = KitchenSinkFiles();
        files["types/types.yaml"] = files["types/types.yaml"].Replace(
            "  - typeId: Principal\n    isAbstract: true\n",
            "  - typeId: Principal\n    isAbstract: true\n" + block);
        Assert.Contains(block, files["types/types.yaml"]);
        return files;
    }

    [Fact]
    public async Task WriteAccess_ReachesCompiledOutputRoundTripGraphAndDocs_AndPlainModelStaysWithoutIt()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model without the key serializes without any 'writeAccess' member and keeps its minEngineVersion.
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain-wa", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var plainYaml = await ToYamlAsync(_fixture, plain);
        Assert.DoesNotContain("writeAccess", plainYaml);
        Assert.All(plain.Types!, t => Assert.Null(t.WriteAccess));
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks-wa", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithWriteAccess(
                "    writeAccess:\n      principals: [ Interactive ]\n      channels: [ System.Ai/KnowledgeTools ]\n"),
            ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the block.
        var principal = compiled.Types!.Single(t => t.TypeId.Name == "Principal");
        Assert.Equal([CkWritePrincipals.Interactive], principal.WriteAccess!.Principals!);
        Assert.Equal(["System.Ai/KnowledgeTools"], principal.WriteAccess.Channels!);
        Assert.Null(compiled.Types!.Single(t => t.TypeId.Name == "Account").WriteAccess);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Contains("writeAccess:", yaml);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.Equal(["System.Ai/KnowledgeTools"],
            readBack.Types!.Single(t => t.TypeId.Name == "Principal").WriteAccess!.Channels!);

        // minEngineVersion is raised, so an engine that predates the field refuses the model (message 126) instead of
        // ignoring the restriction.
        Assert.Equal(CkEngineVersion.WriteAccessMinEngineVersion, compiled.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.WriteAccessMinEngineVersion}", yaml);
        var refusal = new OperationResult();
        Assert.False(CkEngineVersion.CheckModel(compiled, "ks", refusal, new Version(3, 5, 70)));
        Assert.Equal(126, Assert.Single(refusal.Messages).MessageNumber);

        // The resolved graph carries the declared block on the declaring type only; the derived type inherits it at
        // runtime through its base chain.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        Assert.NotNull(graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Principal")].WriteAccess);
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.Null(account.WriteAccess);
        Assert.Contains(account.BaseTypes, b => b.BaseCkTypeId == new CkId<CkTypeId>("KitchenSink-1.0.0/Principal"));

        // Docs generator: the block is listed on the declaring type.
        var docs = Path.Combine(_fixture.Root, "docs-wa");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("Write access: principals `Interactive`; channels `System.Ai/KnowledgeTools`", types);
    }

    [Theory]
    [InlineData("    writeAccess:\n      principals: [ Robot ]\n", 143, "unknown principal kind 'Robot'")]
    [InlineData("    writeAccess:\n      channels: [ claude-agent-gerald-wks-1 ]\n", 143, "invalid channel")]
    [InlineData("    writeAccess:\n      principals: []\n", 143, "'principals' is an empty list")]
    [InlineData("    writeAccess:\n      principals: [ Interactive ]\n      clients: [ x ]\n", 27, "clients")]
    public async Task WriteAccess_Invalid_FailsToCompile(string block, int messageNumber, string expectedText)
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks-wa-bad", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithWriteAccess(block), ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages, m => m.MessageNumber == messageNumber);
        Assert.Contains(expectedText, message.MessageText);
    }

    [Fact]
    public async Task WriteAccess_InACkLanguage1Model_FailsWith90()
    {
        await PublishSystemAsync(_fixture);

        var files = new Dictionary<string, string>
        {
            ["types/types.yaml"] = "types:\n  - typeId: Note\n    derivedFromCkTypeId: ${System}/Entity\n" +
                                   "    writeAccess:\n      principals: [ Interactive ]\n"
        };
        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("v1-wa", "Notes-1.0.0", ["System-[2.5,3.0)"], files),
                operationResult));

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 90 && m.MessageText.Contains("writeAccess"));
    }

    [Theory]
    [InlineData("          timeoutSeconds: 30\n          handler: pipeline\n          mode: async\n", "pipeline")]
    [InlineData("          mode: later\n", "unknown mode")]
    public async Task MethodMode_Invalid_FailsWith142NamingTheMethod(string execution, string expectedText)
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithHandler(execution), ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages, m => m.MessageNumber == 142);
        Assert.Contains("Unlock-1", message.MessageText);
        Assert.Contains(expectedText, message.MessageText);
    }

    [Fact]
    public async Task MethodHandler_SensitiveParameterWithPipeline_FailsWith132_AndServiceStaysAllowed()
    {
        // AB#7004 (OD-9): the kitchen sink's ChangePassword-1 has the sensitive parameter 'newPassword'.
        await PublishSystemAsync(_fixture);

        // Service handler (explicit) compiles.
        var service = KitchenSinkFiles();
        service["types/types.yaml"] = System.Text.RegularExpressions.Regex.Replace(service["types/types.yaml"],
            @"^(\s+)timeoutSeconds: 15$", "$1timeoutSeconds: 15\n$1handler: service",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.Contains("handler: service", service["types/types.yaml"]);
        await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks-service", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], service, ckLanguage: 2));

        // Pipeline handler is refused.
        var pipeline = KitchenSinkFiles();
        pipeline["types/types.yaml"] = System.Text.RegularExpressions.Regex.Replace(pipeline["types/types.yaml"],
            @"^(\s+)timeoutSeconds: 15$", "$1timeoutSeconds: 15\n$1handler: pipeline",
            System.Text.RegularExpressions.RegexOptions.Multiline);
        Assert.Contains("handler: pipeline", pipeline["types/types.yaml"]);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks-pipeline", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                pipeline, ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages, m => m.MessageNumber == 132);
        Assert.Contains("ChangePassword-1", message.MessageText);
        Assert.Contains("KitchenSink-1.0.0/Principal", message.MessageText);
        Assert.Contains("'newPassword'", message.MessageText);
        Assert.Contains("execution.handler: service", message.MessageText);
    }

    /// <summary>The kitchen sink with a method added to the (concrete) type Account.</summary>
    private static Dictionary<string, string> KitchenSinkWithAccountMethod(string method)
    {
        var files = KitchenSinkFiles();
        files["types/types.yaml"] = files["types/types.yaml"].Replace("      - methodId: Unlock-1",
            method.TrimEnd('\n') + "\n      - methodId: Unlock-1");
        Assert.Contains(method.TrimEnd('\n'), files["types/types.yaml"]);
        return files;
    }

    [Fact]
    public async Task ReplacesGenericCreate_ReachesCompiledOutputRoundTripGraphDocsAndMinEngineVersion_AndDefaultStaysByteIdentical()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model that does not use the key has no 'replacesGenericCreate' member and keeps the CK v2 floor.
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        Assert.DoesNotContain("replacesGenericCreate", await ToYamlAsync(_fixture, plain));
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithAccountMethod(
                "      - methodId: Provision-1\n        kind: Static\n        replacesGenericCreate: true\n"),
            ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the value.
        var provision = compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!
            .Single(m => m.MethodId == "Provision-1");
        Assert.True(provision.ReplacesGenericCreate);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Contains("replacesGenericCreate: true", yaml);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.True(readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!
            .Single(m => m.MethodId == "Provision-1").ReplacesGenericCreate);

        // minEngineVersion is raised, so an engine that predates the flag refuses the model (message 126).
        Assert.Equal(CkEngineVersion.ReplacesGenericCreateMinEngineVersion, compiled.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.ReplacesGenericCreateMinEngineVersion}", yaml);
        var refusal = new OperationResult();
        Assert.False(CkEngineVersion.CheckModel(compiled, "ks", refusal, new Version(3, 5, 31)));
        Assert.Equal(126, Assert.Single(refusal.Messages).MessageNumber);

        // The resolved graph carries it; the other methods keep the default.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.True(account.AllMethods["Provision-1"].ReplacesGenericCreate);
        Assert.False(account.AllMethods["Unlock-1"].ReplacesGenericCreate);
        Assert.False(account.AllMethods["ChangePassword-1"].ReplacesGenericCreate);

        // Docs generator: the flagged method is marked, the others are not.
        var docs = Path.Combine(_fixture.Root, "docs");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("| Provision-1 (replaces generic create) | Static |", types);
        Assert.Contains("| Unlock-1 | Instance |", types);
    }

    [Fact]
    public async Task DataAccess_ReachesCompiledOutputRoundTripGraphDocsAndMinEngineVersion_AndDefaultStaysByteIdentical()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model that does not use the key has no 'dataAccess' member and keeps the CK v2 floor.
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        Assert.DoesNotContain("dataAccess", await ToYamlAsync(_fixture, plain));
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithAccountMethod(
                "      - methodId: Peek-1\n        authorization:\n          roles: [ Reader ]\n          dataAccess: Read\n"),
            ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the value.
        var peek = compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single(m => m.MethodId == "Peek-1");
        Assert.Equal(CkMethodDataAccessDto.Read, peek.Authorization!.DataAccess);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Contains("dataAccess: Read", yaml);
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.Equal(CkMethodDataAccessDto.Read, readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!
            .Single(m => m.MethodId == "Peek-1").Authorization!.DataAccess);

        // minEngineVersion is raised, so an engine that predates the field refuses the model (message 126).
        Assert.Equal(CkEngineVersion.DataAccessMinEngineVersion, compiled.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.DataAccessMinEngineVersion}", yaml);
        var refusal = new OperationResult();
        Assert.False(CkEngineVersion.CheckModel(compiled, "ks", refusal, new Version(3, 5, 31)));
        Assert.Equal(126, Assert.Single(refusal.Messages).MessageNumber);

        // The resolved graph carries the effective value; the other methods are Write.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.Equal(CkMethodDataAccessDto.Read, account.AllMethods["Peek-1"].DataAccess);
        Assert.Equal(CkMethodDataAccessDto.Write, account.AllMethods["Unlock-1"].DataAccess);
        Assert.Equal(CkMethodDataAccessDto.Write, account.AllMethods["ChangePassword-1"].DataAccess);

        // Docs generator: the Read method is marked, the others are not.
        var docs = Path.Combine(_fixture.Root, "docs");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("| Peek-1 (data access: Read) | Instance |", types);
        Assert.Contains("| Unlock-1 | Instance |", types);
    }

    [Theory]
    [InlineData("      - methodId: Peek-1\n        authorization:\n          dataAccess: Delete\n")]
    [InlineData("      - methodId: Peek-1\n        authorization:\n          dataAccess: read\n")]
    public async Task DataAccess_AValueOutsideReadAndWrite_IsRejectedByTheCompiler(string method)
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithAccountMethod(method), ckLanguage: 2), operationResult));

        Assert.True(operationResult.HasErrors);
        Assert.Contains(operationResult.Messages, m => m.MessageText.Contains("dataAccess", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DataAccess_ReadTogetherWithReplacesGenericCreate_FailsWith135()
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithAccountMethod("      - methodId: Provision-1\n        kind: Static\n        replacesGenericCreate: true\n" +
                                             "        authorization:\n          roles: [ Admin ]\n          dataAccess: Read\n"),
                ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages.Where(m => m.MessageNumber == 135).Take(1));
        Assert.Contains("Provision-1", message.MessageText);
        Assert.Contains("creating an entity is a write", message.MessageText);
    }

    [Fact]
    public async Task DataAccess_InACkLanguage1Model_FailsWith90()
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("v1", "V1Model-1.0.0", ["System-[2.5,3.0)"],
                new Dictionary<string, string>
                {
                    ["types/t.yaml"] = "types:\n  - typeId: Gadget\n    derivedFromCkTypeId: ${System}/Entity\n" +
                                       "    methods:\n      - methodId: Peek-1\n        authorization:\n          dataAccess: Read\n"
                }), operationResult));

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 90);
    }

    [Theory]
    [InlineData("      - methodId: Provision-1\n        replacesGenericCreate: true\n", "Static")]
    [InlineData("      - methodId: Provision-1\n        kind: Static\n        replacesGenericCreate: true\n" +
                "      - methodId: Build-1\n        kind: Static\n        replacesGenericCreate: true\n", "at most one")]
    public async Task ReplacesGenericCreate_Invalid_FailsWith133NamingTheMethod(string method, string expectedText)
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithAccountMethod(method), ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages.Where(m => m.MessageNumber == 133).Take(1));
        Assert.Contains("Provision-1", message.MessageText);
        Assert.Contains(expectedText, message.MessageText);
    }

    [Fact]
    public async Task ReplacesGenericCreate_InACkLanguage1Model_FailsWith90()
    {
        await PublishSystemAsync(_fixture);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("v1", "V1Model-1.0.0", ["System-[2.5,3.0)"],
                new Dictionary<string, string>
                {
                    ["types/t.yaml"] = "types:\n  - typeId: Gadget\n    derivedFromCkTypeId: ${System}/Entity\n" +
                                       "    methods:\n      - methodId: Make-1\n        kind: Static\n        replacesGenericCreate: true\n"
                }), operationResult));

        Assert.Contains(operationResult.Messages,
            m => m.MessageNumber == 90 && m.MessageText.Contains("replacesGenericCreate"));
    }

    [Fact]
    public async Task SensitiveResult_ReachesCompiledOutputRoundTripGraphDocsAndMinEngineVersion_AndDefaultStaysByteIdentical()
    {
        await PublishSystemAsync(_fixture);

        // Golden: a model that does not use the marker has no sensitive result and keeps the CK v2 floor.
        var plain = await _fixture.CompileAsync(_fixture.WriteSource("plain", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var plainYaml = await ToYamlAsync(_fixture, plain);
        Assert.All(plain.Types!.SelectMany(t => t.Methods ?? []), m => Assert.False(m.Result?.Sensitive ?? false));
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithAccountMethod(
                "      - methodId: IssueToken-1\n        result:\n          valueType: String\n          sensitive: true\n"),
            ckLanguage: 2));

        // Compiled model, serialized YAML and read-back carry the marker.
        var issue = compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!.Single(m => m.MethodId == "IssueToken-1");
        Assert.True(issue.Result!.Sensitive);
        var yaml = await ToYamlAsync(_fixture, compiled);
        Assert.Equal(CountOf(plainYaml, "sensitive: true") + 1, CountOf(yaml, "sensitive: true"));
        var operationResult = new OperationResult();
        var readBack = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(yaml, "ks.yaml", operationResult);
        Assert.False(operationResult.HasErrors, string.Join("; ", operationResult.Messages));
        Assert.True(readBack.Types!.Single(t => t.TypeId.Name == "Account").Methods!
            .Single(m => m.MethodId == "IssueToken-1").Result!.Sensitive);

        // minEngineVersion is raised, so an engine that predates the marker refuses the model (message 126).
        Assert.Equal(CkEngineVersion.SensitiveResultMinEngineVersion, compiled.MinEngineVersion);
        Assert.Contains($"minEngineVersion: {CkEngineVersion.SensitiveResultMinEngineVersion}", yaml);
        var refusal = new OperationResult();
        Assert.False(CkEngineVersion.CheckModel(compiled, "ks", refusal, new Version(3, 5, 34)));
        Assert.Equal(126, Assert.Single(refusal.Messages).MessageNumber);

        // The resolved graph carries it; the other methods keep the default.
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var account = graph.Types[new CkId<CkTypeId>("KitchenSink-1.0.0/Account")];
        Assert.True(account.AllMethods["IssueToken-1"].HasSensitiveResult);
        Assert.False(account.AllMethods["Unlock-1"].HasSensitiveResult);
        Assert.False(account.AllMethods["ChangePassword-1"].HasSensitiveResult);

        // Docs generator: the sensitive result is marked, the others are not.
        var docs = Path.Combine(_fixture.Root, "docs");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("| IssueToken-1 | Instance |  | String (sensitive) |", types);
        Assert.Contains("| ChangePassword-1 |", types);
        Assert.DoesNotContain("Record (sensitive)", types);
    }

    private static int CountOf(string text, string value) =>
        (text.Length - text.Replace(value, "", StringComparison.Ordinal).Length) / value.Length;

    [Theory]
    [InlineData("          valueType: Record\n          valueCkRecordId: ${this}/Address\n")]
    [InlineData("          valueType: Enum\n          valueCkEnumId: ${this}/Mode\n")]
    [InlineData("          valueType: Int\n")]
    public async Task SensitiveResult_EveryResultKindCompiles_ServiceHandlerIncluded(string result)
    {
        await PublishSystemAsync(_fixture);

        var compiled = await _fixture.CompileAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithAccountMethod(
                "      - methodId: IssueToken-1\n        result:\n" + result + "          sensitive: true\n" +
                "        execution:\n          timeoutSeconds: 30\n          handler: service\n"),
            ckLanguage: 2));

        Assert.True(compiled.Types!.Single(t => t.TypeId.Name == "Account").Methods!
            .Single(m => m.MethodId == "IssueToken-1").Result!.Sensitive);
    }

    [Fact]
    public async Task SensitiveResult_WithPipelineHandler_FailsWith134NamingMethodAndType_AndWith132WhenAParameterIsSensitiveToo()
    {
        await PublishSystemAsync(_fixture);
        const string pipeline = "        execution:\n          timeoutSeconds: 30\n          handler: pipeline\n";

        // A pipeline method with a non-sensitive result compiles (unchanged).
        await _fixture.CompileAsync(_fixture.WriteSource("ok", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
            KitchenSinkWithAccountMethod("      - methodId: IssueToken-1\n        result:\n          valueType: String\n" + pipeline),
            ckLanguage: 2));

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks-pipeline", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithAccountMethod("      - methodId: IssueToken-1\n        result:\n          valueType: String\n" +
                                             "          sensitive: true\n" + pipeline), ckLanguage: 2), operationResult));

        var message = Assert.Single(operationResult.Messages, m => m.MessageNumber == 134);
        Assert.Contains("IssueToken-1", message.MessageText);
        Assert.Contains("KitchenSink-1.0.0/Account", message.MessageText);
        Assert.Contains("execution.handler: service", message.MessageText);

        // Both messages are reported when a parameter and the result are sensitive.
        var both = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("ks-both", "KitchenSink-1.0.0", ["System-[2.5,3.0)"],
                KitchenSinkWithAccountMethod("      - methodId: IssueToken-1\n        parameters:\n          - name: seed\n" +
                                             "            valueType: String\n            sensitive: true\n" +
                                             "        result:\n          valueType: String\n          sensitive: true\n" + pipeline),
                ckLanguage: 2), both));
        Assert.Contains(both.Messages, m => m.MessageNumber == 132);
        Assert.Contains(both.Messages, m => m.MessageNumber == 134);
    }

    [Fact]
    public async Task SecuritySensitive_ReachesCompiledOutputGraphAndDocs_AndRequiresCkLanguage2()
    {
        // AB#6269
        await PublishSystemAsync(_fixture);
        var files = KitchenSinkFiles();
        files["attributes/attributes.yaml"] = files["attributes/attributes.yaml"]
            .Replace("  - id: PasswordHash\n    valueType: String", "  - id: PasswordHash\n    valueType: String\n    securitySensitive: true");

        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], files, ckLanguage: 2));
        Assert.True(compiled.Attributes!.Single(a => a.AttributeId.Name == "PasswordHash").SecuritySensitive);
        Assert.All(compiled.Attributes!.Where(a => a.AttributeId.Name != "PasswordHash"), a => Assert.Null(a.SecuritySensitive));
        Assert.Contains("securitySensitive: true", await ToYamlAsync(_fixture, compiled));

        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var docs = Path.Combine(_fixture.Root, "docs-security");
        await _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>()
            .GenerateAttributesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var attributes = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Attributes.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("Security-sensitive: `true`", attributes);

        // ckLanguage 1: the key is a CK v2 feature (message 90)
        var v1Files = new Dictionary<string, string>
        {
            ["attributes/attributes.yaml"] = "attributes:\n  - id: PasswordHash\n    valueType: String\n    securitySensitive: true\n"
        };
        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("v1", "V1Sensitive-1.0.0", ["System-[2.5,3.0)"], v1Files),
                operationResult));
        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 90 && m.MessageText.Contains("securitySensitive"));
    }

    [Fact]
    public async Task RangeRetention_MajorQualifiesForeignInterfaceReferences_AndResolvesLater()
    {
        await PublishSystemAsync(_rangeRetention);
        await _rangeRetention.CompileAndPublishAsync(_rangeRetention.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));

        var consumer = await _rangeRetention.CompileAndPublishAsync(_rangeRetention.WriteSource("consumer",
            "Consumer-1.0.0", ["System-[2.5,3.0)", "KitchenSink-[1.0,2.0)"], new Dictionary<string, string>
            {
                ["types/badge.yaml"] = """
                    types:
                      - typeId: Badge
                        derivedFromCkTypeId: ${System}/Entity
                        implements:
                          - ${KitchenSink}/Named-1
                        attributes:
                          - id: ${System}/Name
                            name: Name
                    """
            }, ckLanguage: 2));

        Assert.Equal("KitchenSink@1/Named-1", consumer.Types!.Single().Implements!.Single().FullName);

        var graph = await _rangeRetention.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(consumer, new OriginFileResolver("-"), new OperationResult());
        var badge = graph.Types[new CkId<CkTypeId>("Consumer-1.0.0/Badge")];
        Assert.Equal("KitchenSink-1.0.0/Named-1", badge.AllImplementedInterfaces.Single().FullName);
    }

    [Fact]
    public async Task Docs_ListInterfacesImplementsAndMethods()
    {
        await PublishSystemAsync(_fixture);
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        var docs = Path.Combine(_fixture.Root, "docs");
        var generator = _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>();

        await generator.GenerateInterfacesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0");
        await generator.GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");

        var files = Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories);
        var interfaces = await File.ReadAllTextAsync(files.Single(f => f.EndsWith("Interfaces.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("Named-1", interfaces);
        Assert.Contains("| Name | False | String | System/Name-1 |", interfaces);
        Assert.True(interfaces.Contains("Implemented by: `KitchenSink/Account`, `KitchenSink/Principal`"), interfaces);
        var types = await File.ReadAllTextAsync(files.Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("Implements: `KitchenSink/Named-1`, `KitchenSink/Serialized-1`", types);
        Assert.Contains("| ChangePassword-1 | Instance | newPassword: String, mode: Enum | Record | KitchenSink/Principal |", types);
    }

    private static Dictionary<string, string> KitchenSinkWithModifiers()
    {
        // F1.1-S4 (AB#5907): visibility / derivable on every element kind that carries them.
        var files = KitchenSinkFiles();
        files["attributes/attributes.yaml"] = files["attributes/attributes.yaml"]
            .Replace("  - id: PasswordHash\n    valueType: String", "  - id: PasswordHash\n    valueType: String\n    visibility: Internal");
        files["records/address.yaml"] = files["records/address.yaml"]
            .Replace("  - recordId: Address", "  - recordId: Address\n    derivable: Any");
        files["enums/mode.yaml"] = files["enums/mode.yaml"]
            .Replace("  - enumId: Mode", "  - enumId: Mode\n    visibility: Internal");
        files["interfaces/named.yaml"] = files["interfaces/named.yaml"]
            .Replace("  - interfaceId: Serialized-1", "  - interfaceId: Serialized-1\n    visibility: Internal");
        files["types/types.yaml"] = files["types/types.yaml"]
            .Replace("  - typeId: Principal", "  - typeId: Principal\n    derivable: Any")
            .Replace("  - typeId: Account", "  - typeId: Account\n    visibility: Internal")
            .Replace("      - methodId: Unlock-1", "      - methodId: Unlock-1\n        visibility: Internal")
            // AB#6334 (129): the method that uses the internal enum Mode must be internal, too.
            .Replace("      - methodId: ChangePassword-1", "      - methodId: ChangePassword-1\n        visibility: Internal");
        files["associations/roles.yaml"] = """
            associationRoles:
              - id: Owns
                inboundName: OwnedBy
                outboundName: Owns
                inboundMultiplicity: N
                outboundMultiplicity: N
                visibility: Internal
            """;
        return files;
    }

    [Fact]
    public async Task Compile_ckv2_modifiers_reach_compiled_output_graph_and_docs()
    {
        await PublishSystemAsync(_fixture);
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkWithModifiers(), ckLanguage: 2));

        Assert.Equal(CkDerivableDto.Any, compiled.Types!.Single(t => t.TypeId.Name == "Principal").Derivable);
        var account = compiled.Types!.Single(t => t.TypeId.Name == "Account");
        Assert.Equal(CkVisibilityDto.Internal, account.Visibility);
        Assert.Null(account.Derivable);
        Assert.Equal(CkVisibilityDto.Internal, account.Methods!.Single().Visibility);
        Assert.Equal(CkVisibilityDto.Internal, compiled.Attributes!.Single(a => a.AttributeId.Name == "PasswordHash").Visibility);
        Assert.Equal(CkDerivableDto.Any, compiled.Records!.Single().Derivable);
        Assert.Equal(CkVisibilityDto.Internal, compiled.Enums!.Single().Visibility);
        Assert.Equal(CkVisibilityDto.Internal, compiled.Interfaces!.Single(i => i.InterfaceId.FullName == "Serialized-1").Visibility);
        Assert.Equal(CkVisibilityDto.Internal, compiled.AssociationRoles!.Single().Visibility);

        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        Assert.Equal(CkDerivableDto.Model, graph.Types["KitchenSink/Account"].Derivable);
        Assert.Equal(CkDerivableDto.Any, graph.Types["KitchenSink/Principal"].Derivable);

        var docs = Path.Combine(_fixture.Root, "docs-modifiers");
        var generator = _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>();
        await generator.GenerateTypesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0", "/docs/");
        var types = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Types.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("Visibility: `Internal`", types);
        Assert.Contains("Derivable: `Model`", types);
        Assert.Contains("| Unlock-1 (internal) |", types);
    }

    [Fact]
    public async Task Compile_ckv2_interface_completion_reaches_graph_and_docs()
    {
        // F1.1-S5 (AB#5908)
        await PublishSystemAsync(_fixture);
        var files = KitchenSinkFiles();
        files["associations/roles.yaml"] = """
            associationRoles:
              - id: Owns
                inboundName: OwnedBy
                outboundName: Owns
                inboundMultiplicity: N
                outboundMultiplicity: N
            """;
        files["interfaces/labeled.yaml"] = """
            interfaces:
              - interfaceId: Labeled-1
                deprecated: true
                extends:
                  - ${this}/Named-1
                associations:
                  - id: ${this}/Owns
                    targetCkInterfaceId: ${this}/Serialized-1
                    isOptional: true
                methods:
                  - methodId: Relabel-1
                    parameters:
                      - name: mode
                        valueType: Enum
                        valueCkEnumId: ${this}/Mode
            """;
        files["types/types.yaml"] = files["types/types.yaml"].Replace("""
                implements:
                  - ${this}/Serialized-1
            """, """
                implements:
                  - ${this}/Serialized-1
                  - ${this}/Labeled-1
                associations:
                  - id: ${this}/Owns
                    targetCkTypeId: ${System}/Entity
                    targetCkInterfaceId: ${this}/Serialized-1
            """);
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], files, ckLanguage: 2));

        var labeled = compiled.Interfaces!.Single(i => i.InterfaceId.FullName == "Labeled-1");
        Assert.Equal("KitchenSink-1.0.0/Named-1", labeled.Extends!.Single().FullName);
        Assert.Equal("KitchenSink-1.0.0/Mode-1", labeled.Methods!.Single().Parameters![0].ValueCkEnumId!.FullName);
        Assert.Equal("KitchenSink-1.0.0/Serialized-1",
            compiled.Types!.Single(t => t.TypeId.Name == "Account").Associations!.Single().TargetCkInterfaceId!.FullName);

        var graph = await _fixture.Services.GetRequiredService<ICatalogModelResolver>()
            .HardResolveAsync(compiled, new OriginFileResolver("-"), new OperationResult());
        Assert.Contains(graph.Types["KitchenSink/Account"].AllImplementedInterfaces, i => i.ElementId.FullName == "Named-1");
        Assert.Equal(["Name"], graph.Interfaces["KitchenSink/Labeled-1"].AllAttributes.Values.Select(a => a.AttributeName));

        var docs = Path.Combine(_fixture.Root, "docs-interfaces");
        var generator = _fixture.Services.GetRequiredService<Engine.Documentation.IContentGenerator>();
        await generator.GenerateInterfacesMarkdownTable(graph, docs, compiled.ModelId, "1.0.0");
        var interfaces = await File.ReadAllTextAsync(
            Directory.GetFiles(docs, "*.md", SearchOption.AllDirectories).Single(f => f.EndsWith("Interfaces.md")),
            TestContext.Current.CancellationToken);
        Assert.Contains("**Deprecated.**", interfaces);
        Assert.Contains("Extends: `KitchenSink/Named-1`", interfaces);
        Assert.Contains("| KitchenSink/Owns-1 | KitchenSink/Serialized-1 | any | True | KitchenSink/Labeled-1 |", interfaces);
        Assert.Contains("| Relabel-1 | Instance | mode: Enum | - | KitchenSink/Labeled-1 |", interfaces);
    }

    [Fact]
    public async Task Compile_ckv2_sets_minEngineVersion_and_publishes_under_v3()
    {
        // F1.1-S6 (AB#5909)
        await PublishSystemAsync(_fixture);
        var compiled = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));

        Assert.Equal(Engine.Versioning.CkEngineVersion.CkV2MinEngineVersion, compiled.MinEngineVersion);
        Assert.True(File.Exists(Path.Combine(_fixture.CatalogDir, "ck-models/v3/k/KitchenSink/1/ck-kitchensink-1.0.0.json")));
        Assert.True(File.Exists(Path.Combine(_fixture.CatalogDir, "ck-models/v2/s/System/2/ck-system-2.5.0.json")));
        Assert.False(Directory.Exists(Path.Combine(_fixture.CatalogDir, "ck-models/v2/k")));
        Assert.Contains("minEngineVersion: 3.5.1", await ToYamlAsync(_fixture, compiled));
    }

    [Fact]
    public async Task V1_model_on_a_v2_dependency_inherits_minEngineVersion_and_goes_to_v3()
    {
        // Review G3 E-M4: an engine that cannot read the dependency must not see the dependent either.
        await PublishSystemAsync(_fixture);
        await _fixture.CompileAndPublishAsync(_fixture.WriteSource("ks", "KitchenSink-1.0.0",
            ["System-[2.5,3.0)"], KitchenSinkFiles(), ckLanguage: 2));
        var consumer = await _fixture.CompileAndPublishAsync(_fixture.WriteSource("v1consumer", "Consumer-1.0.0",
            ["System-[2.5,3.0)", "KitchenSink-[1.0,2.0)"], new Dictionary<string, string>
            {
                ["types/t.yaml"] = "types:\n  - typeId: Gadget\n    derivedFromCkTypeId: ${System}/Entity\n" +
                                   "    attributes:\n      - id: ${KitchenSink}/Serial\n        name: Serial\n        isOptional: true\n"
            }));

        Assert.Null(consumer.CkLanguage);
        Assert.Equal(Engine.Versioning.CkEngineVersion.CkV2MinEngineVersion, consumer.MinEngineVersion);
        Assert.True(File.Exists(Path.Combine(_fixture.CatalogDir, "ck-models/v3/c/Consumer/1/ck-consumer-1.0.0.json")));
        Assert.False(Directory.Exists(Path.Combine(_fixture.CatalogDir, "ck-models/v2/c")));
    }

    [Fact]
    public async Task Dependency_requiring_a_newer_engine_fails_with_126()
    {
        // Pin the running engine: DebugL is 999.0.0, CI 0.1.* (check skipped), release builds 3.x (AB#6274).
        using var _ = CkEngineVersion.OverrideCurrentForTests(new Version(3, 4, 149));
        await PublishSystemAsync(_fixture);
        var system = await _fixture.CompileAsync(_fixture.WriteSource("system26", "System-2.6.0", null,
            new Dictionary<string, string>
            {
                ["attributes/attributes.yaml"] = "attributes:\n  - id: Name\n    valueType: String\n",
                ["types/entity.yaml"] = "types:\n  - typeId: Entity\n    isAbstract: true\n"
            }));
        system.MinEngineVersion = "1000.0.0";
        // The catalog service resolves before it publishes and would refuse the model (126); write it directly.
        await _fixture.Services.GetServices<ICatalog>().OfType<LocalFileSystemCatalog>().Single()
            .PublishAsync(system, force: true);

        var operationResult = new OperationResult();
        await Assert.ThrowsAnyAsync<Exception>(() => _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileInMemoryAsync(_fixture.WriteSource("dependent", "Dependent-1.0.0", ["System-[2.6,3.0)"],
                new Dictionary<string, string>
                {
                    ["types/thing.yaml"] = "types:\n  - typeId: Thing\n    derivedFromCkTypeId: ${System}/Entity\n"
                }), operationResult));

        Assert.Contains(operationResult.Messages, m => m.MessageNumber == 126 && m.MessageText.Contains("1000.0.0"));
    }

    [Fact]
    public async Task Elements_in_the_wrong_folder_warn_with_110()
    {
        await PublishSystemAsync(_fixture);
        var files = KitchenSinkFiles();
        files["types/types.yaml"] += "\ninterfaces:\n  - interfaceId: Stray-1\n    attributes:\n      - id: ${System}/Name\n        name: Name\n";
        var operationResult = new OperationResult();

        var compiled = await _fixture.Services.GetRequiredService<ICompilerService>().CompileInMemoryAsync(
            _fixture.WriteSource("ks-stray", "KitchenSink-1.0.0", ["System-[2.5,3.0)"], files, ckLanguage: 2),
            operationResult);

        var warning = Assert.Single(operationResult.Messages, m => m.MessageNumber == 110);
        Assert.Equal(Contracts.Messages.MessageLevel.Warning, warning.MessageLevel);
        Assert.Contains("'interfaces'", warning.MessageText);
        Assert.Contains("'interfaces/'", warning.MessageText);
        Assert.DoesNotContain(compiled.Interfaces!, i => i.InterfaceId.FullName == "Stray-1");
    }

    private static async Task<string> ToYamlAsync(CkCompileFixture fixture, CkCompiledModelRoot model)
    {
        await using var memoryStream = new MemoryStream();
        await using (var writer = new StreamWriter(memoryStream, new UTF8Encoding(false), 4096, true))
        {
            await fixture.Services.GetRequiredService<ICkSerializer>().SerializeAsync(writer, model);
        }

        return Encoding.UTF8.GetString(memoryStream.ToArray());
    }
}
