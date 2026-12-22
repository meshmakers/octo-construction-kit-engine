using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.Serialization;
using Meshmakers.Octo.ConstructionKit.Tests.Shared;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.Serializers;

/// <summary>
///     AB#11729: every YAML reader of the CK engine refuses a document outside the bounds of
///     <c>YamlDocumentGuard</c> with a finding, whatever its encoding. Each case runs with its own time and memory limit.
/// </summary>
[Collection(ChildProcessCollection.Name)]
public class YamlReaderBoundsTests
{
    private const string CkModel = nameof(CkModel);
    private const string CkElements = nameof(CkElements);
    private const string CkMigrationMeta = nameof(CkMigrationMeta);
    private const string CkMigrationScript = nameof(CkMigrationScript);
    private const string CkMigrationMetaFile = nameof(CkMigrationMetaFile);
    private const string CkMigrationScriptStream = nameof(CkMigrationScriptStream);
    private const string BlueprintSchema = nameof(BlueprintSchema);
    private const string BlueprintDraftManifest = nameof(BlueprintDraftManifest);
    private const string BlueprintDraftSeed = nameof(BlueprintDraftSeed);

    private const string SecretLint = nameof(SecretLint);
    private const string BlueprintDraftSecretLint = nameof(BlueprintDraftSecretLint);

    private const string RecursiveRecordSeed = """
        entities:
          - rtId: aaaa00000000000000000001
            ckTypeId: System/Entity
            attributes:
              - id: System/Record
                value: &r
                  attributes:
                    - id: System/Record
                      value: *r
        """;

    /// <summary>YamlDocumentRefused of the construction kit message catalog.</summary>
    private const int YamlDocumentRefused = 180;

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entryPoint in new[]
                 {
                     CkModel, CkElements, CkMigrationMeta, CkMigrationScript, BlueprintSchema, BlueprintDraftManifest,
                     BlueprintDraftSeed
                 })
        {
            foreach (var document in YamlOutOfBoundsDocuments.All)
            {
                data.Add(entryPoint, document, YamlOutOfBoundsDocuments.Utf8);
            }
        }

        foreach (var entryPoint in new[] { CkMigrationMetaFile, CkMigrationScriptStream, SecretLint, BlueprintDraftSecretLint })
        {
            data.Add(entryPoint, YamlOutOfBoundsDocuments.RecursiveValue, YamlOutOfBoundsDocuments.Utf8);
        }

        foreach (var entryPoint in new[]
                 {
                     CkModel, CkElements, CkMigrationMeta, CkMigrationMetaFile, CkMigrationScriptStream, BlueprintSchema,
                     BlueprintDraftManifest, BlueprintDraftSeed
                 })
        {
            foreach (var encoding in YamlOutOfBoundsDocuments.OtherEncodings)
            {
                data.Add(entryPoint, YamlOutOfBoundsDocuments.RecursiveValue, encoding);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task DocumentOutsideTheBounds_IsRefused(string entryPoint, string document, string encoding)
    {
        var outcome = await ChildProcessProbe.RunAsync(typeof(YamlReaderBoundsTests), nameof(Probe),
            $"{entryPoint}|{document}|{encoding}", TestContext.Current.CancellationToken);

        var expected = entryPoint switch
        {
            BlueprintDraftManifest => $"finding {BlueprintDraftValidationCodes.ManifestUnreadable}",
            BlueprintDraftSeed or SecretLint or BlueprintDraftSecretLint =>
                $"finding {BlueprintDraftValidationCodes.SeedDataFileUnparsable}",
            CkMigrationMeta or CkMigrationScript or CkMigrationMetaFile or CkMigrationScriptStream => nameof(InvalidOperationException),
            _ => $"finding {YamlDocumentRefused}"
        };
        Assert.Equal(expected, outcome);
    }

    /// <summary>The child half: one entry point, one document.</summary>
    [Fact(Explicit = true)]
    public async Task Probe()
    {
        var parts = ChildProcessProbe.Case.Split('|');
        ChildProcessProbe.Report(await RunEntryPointAsync(parts[0], YamlOutOfBoundsDocuments.Create(parts[1]), parts[2]));
    }

    private static async Task<string> RunEntryPointAsync(string entryPoint, string yaml, string encoding)
    {
        const string script = "sourceVersion: 1.0.0\ntargetVersion: 1.0.1\n";
        var result = new OperationResult();
        var stream = Bytes(yaml);
        var serializer = new CkYamlSerializer(new CkSchemaValidator());
        try
        {
            switch (entryPoint)
            {
                case CkModel:
                    await serializer.DeserializeCompiledModelRootAsync(stream, "probe", result);
                    break;
                case CkElements:
                    await serializer.DeserializeElementsAsync(stream, "probe", result);
                    break;
                case CkMigrationMeta:
                    new CkMigrationParser().ParseMeta(Text("ckModelId: Probe\n" + yaml));
                    break;
                case CkMigrationScript:
                    new CkMigrationParser().ParseScript(Text(script + yaml));
                    break;
                case CkMigrationMetaFile:
                    var file = Path.GetTempFileName();
                    try
                    {
                        await File.WriteAllBytesAsync(file,
                            YamlOutOfBoundsDocuments.Encode("ckModelId: Probe\n" + yaml, encoding));
                        await new CkMigrationParser().ParseMetaAsync(file);
                    }
                    finally
                    {
                        File.Delete(file);
                    }

                    break;
                case CkMigrationScriptStream:
                    await new CkMigrationParser().ParseScriptFromStreamAsync(Bytes(script + yaml));
                    break;
                case BlueprintSchema:
                    new BlueprintSchemaValidator().ValidateMetaInYaml(stream, "probe", result);
                    break;
                case BlueprintDraftManifest:
                    return await ValidateDraftAsync(Text("blueprintId: Draft-1.0.0\n" + yaml), "entities: []");
                case BlueprintDraftSeed:
                    return await ValidateDraftAsync(
                        "blueprintId: Draft-1.0.0\nseedDataPath: seed-data/entities.yaml", Text(yaml));
                case BlueprintDraftSecretLint:
                    return await ValidateDraftAsync(
                        "blueprintId: Draft-1.0.0\nseedDataPath: seed-data/entities.yaml", RecursiveRecordSeed);
                case SecretLint:
                    // A caller that loads the seed itself, past the bounded load of the draft validator.
                    var seed = new YamlStream();
                    seed.Load(new StringReader(RecursiveRecordSeed));
                    BlueprintSeedSecretLint.Lint(seed, "probe", new HashSet<string> { "System/Secret-1" }, result);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(entryPoint), entryPoint, null);
            }
        }
        catch (ModelParseException e)
        {
            Assert.Same(result, e.OperationResult);
        }
        catch (InvalidOperationException e)
        {
            return e.GetType().Name;
        }

        return Describe(result.Messages);

        MemoryStream Bytes(string text) => new(YamlOutOfBoundsDocuments.Encode(text, encoding));
        string Text(string text) => YamlOutOfBoundsDocuments.AsText(text, encoding);
    }

    private static async Task<string> ValidateDraftAsync(string manifest, string seed)
    {
        var resolver = A.Fake<IBlueprintSecretAttributeResolver>();
        A.CallTo(() => resolver.ResolveAsync(A<IEnumerable<CkModelIdVersionRange>>._, A<CancellationToken>._))
            .Returns(new BlueprintSecretAttributeResolution(new HashSet<string> { "System/Secret-1" }, []));
        var validator = new BlueprintDraftValidator(new BlueprintYamlSerializer(), resolver);
        var result = await validator.ValidateAsync(new InMemoryBlueprintFileSource(
        [
            new KeyValuePair<string, string>("blueprint.yaml", manifest),
            new KeyValuePair<string, string>("seed-data/entities.yaml", seed)
        ]));
        return Describe(result.Findings.Where(f => f.MessageLevel == MessageLevel.Error));
    }

    private static string Describe(IEnumerable<OperationMessage> messages) =>
        "finding " + string.Join(", ", messages.Select(m => m.MessageNumber));
}
