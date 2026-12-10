namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>
///     The compiler reads CK source files with the extension <c>.yml</c> exactly like <c>.yaml</c>
///     in every element folder (types, records, enums, attributes, associations, interfaces).
/// </summary>
public sealed class CkYmlSourceFilesCompileTests : IDisposable
{
    private const string ThingBody = """
        types:
          - typeId: Thing
            derivedFromCkTypeId: ${this}/Base
            implements:
              - ${this}/Serialized-1
            attributes:
              - id: ${this}/Serial
                name: Serial
        """;

    private readonly CkCompileFixture _fixture = new();

    public void Dispose() => _fixture.Dispose();

    private static Dictionary<string, string> Sources(string extension) => new()
    {
        [$"attributes/attributes.{extension}"] = """
            attributes:
              - id: Serial
                valueType: String
              - id: Street
                valueType: String
            """,
        [$"records/address.{extension}"] = """
            records:
              - recordId: Address
                attributes:
                  - id: ${this}/Street
                    name: Street
            """,
        [$"enums/mode.{extension}"] = """
            enums:
              - enumId: Mode
                values:
                  - key: 0
                    name: Change
                  - key: 1
                    name: Reset
            """,
        [$"associations/link.{extension}"] = """
            associationRoles:
              - id: Link
                inboundName: LinkedFrom
                outboundName: LinksTo
                inboundMultiplicity: N
                outboundMultiplicity: N
            """,
        [$"interfaces/named.{extension}"] = """
            interfaces:
              - interfaceId: Serialized-1
                attributes:
                  - id: ${this}/Serial
                    name: Serial
            """,
        [$"types/base.{extension}"] = "types:\n  - typeId: Base\n    isAbstract: true\n    derivedFromCkTypeId: ${System}/Entity\n",
        [$"types/thing.{extension}"] = ThingBody
    };

    [Fact]
    public async Task Compile_ymlFilesInAllElementFolders_areCompiled()
    {
        await _fixture.CompileAndPublishAsync(_fixture.WriteSystemModel("2.5.0"));
        var compiled = await _fixture.CompileAsync(_fixture.WriteSource("yml-src", "YmlModel-1.0.0", ["System-[2.5,3.0)"],
            Sources("yml"), ckLanguage: 2));

        Assert.Equal(["Base", "Thing"], compiled.Types!.Select(t => t.TypeId.Name).Order());
        Assert.Equal(["Address"], compiled.Records!.Select(r => r.RecordId.Name));
        Assert.Equal(["Mode"], compiled.Enums!.Select(e => e.EnumId.Name));
        Assert.Equal(["Serial", "Street"], compiled.Attributes!.Select(a => a.AttributeId.Name).Order());
        Assert.Equal(["Link"], compiled.AssociationRoles!.Select(a => a.AssociationRoleId.RoleId));
        Assert.Equal(["Serialized-1"], compiled.Interfaces!.Select(i => i.InterfaceId.FullName.Split('/').Last()));
    }

    [Fact]
    public async Task Compile_yamlAndYmlMix_compilesBothFiles()
    {
        var files = Sources("yaml");
        files.Remove("types/thing.yaml");
        files["types/thing.yml"] = ThingBody;
        files["types/other.yaml"] = "types:\n  - typeId: Other\n    derivedFromCkTypeId: ${this}/Base\n";

        await _fixture.CompileAndPublishAsync(_fixture.WriteSystemModel("2.5.0"));
        var compiled = await _fixture.CompileAsync(_fixture.WriteSource("mix-src", "MixModel-1.0.0", ["System-[2.5,3.0)"], files,
            ckLanguage: 2));

        Assert.Equal(["Base", "Other", "Thing"], compiled.Types!.Select(t => t.TypeId.Name).Order());
    }
}
