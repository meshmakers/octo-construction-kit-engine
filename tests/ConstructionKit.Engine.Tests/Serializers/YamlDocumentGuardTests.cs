using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.Serialization;
using Meshmakers.Octo.ConstructionKit.Tests.Shared;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.Serializers;

/// <summary>AB#11729: the bounds of <see cref="YamlDocumentGuard" />, on both sides of each limit.</summary>
public class YamlDocumentGuardTests
{
    private static YamlDocumentRefusal Refusal(string yaml)
    {
        var fromText = Assert.Throws<YamlDocumentRefusedException>(() => YamlDocumentGuard.EnsureWithinLimits(yaml));
        var fromLoad = Assert.Throws<YamlDocumentRefusedException>(() => YamlDocumentGuard.Load(yaml));
        Assert.Equal(fromText.Refusal, fromLoad.Refusal);
        Assert.Equal(fromText.Message, fromLoad.Message);
        return fromText.Refusal;
    }

    private static string Json(string yaml) =>
        YamlDocumentGuard.Load(yaml).Documents[0].ToJsonNode()!.ToJsonString();

    [Theory]
    [InlineData(98)]
    [InlineData(99)]
    public void Depth_CountsSequencesAndMappings_NotTheScalar(int levels)
    {
        // The root mapping is a level.
        var yaml = YamlOutOfBoundsDocuments.Nested(levels);
        if (levels + 1 <= YamlDocumentGuard.MaxDepth)
        {
            Assert.StartsWith("{\"probe\":[[", Json(yaml));
        }
        else
        {
            Assert.Equal(YamlDocumentRefusal.Depth, Refusal(yaml));
        }
    }

    [Theory]
    [InlineData(97)]
    [InlineData(98)]
    public void Depth_CountsAnAliasWhereItStands(int chainLength)
    {
        // The root mapping, its sequence and the chain.
        var yaml = YamlOutOfBoundsDocuments.AliasChain(chainLength);
        if (chainLength + 2 <= YamlDocumentGuard.MaxDepth)
        {
            Assert.StartsWith("{\"probe\":[[1],[[1]],", Json(yaml));
        }
        else
        {
            Assert.Equal(YamlDocumentRefusal.Depth, Refusal(yaml));
        }
    }

    [Fact]
    public void SchemaValidation_AcceptsTheDeepestAllowedDocument()
    {
        var yaml = YamlOutOfBoundsDocuments.Nested(98);
        var result = new OperationResult();

        // Not a CK model, so the schema has findings; the point is that it is evaluated at all.
        Assert.False(new CkSchemaValidator().ValidateElementsInYaml(new MemoryStream(Encoding.UTF8.GetBytes(yaml)),
            "test", result));

        Assert.NotEmpty(result.Messages);
        Assert.All(result.Messages, m => Assert.Equal(27, m.MessageNumber));
    }

    [Theory]
    [InlineData("a: &x\n  b: *x")]
    [InlineData("a: &x [1, *x]")]
    [InlineData("a: [*x, &x 1]")]
    // The name is taken by the outer node while that is open.
    [InlineData("a: &x 1\nb: &x [*x]")]
    // An anchor ends with its document.
    [InlineData("a: &x 1\n---\nb: *x")]
    public void Alias_OfANodeThatIsNotComplete_IsRefused(string yaml) =>
        Assert.Equal(YamlDocumentRefusal.Alias, Refusal(yaml));

    [Fact]
    public void Alias_OfACompleteNode_IsExpanded()
    {
        const string yaml = """
            base: &b
              name: x
              tags: [1, 2]
            copy: *b
            again: [*b, &s text, *s]
            *s : keyed
            """;

        Assert.Equal("""{"base":{"name":"x","tags":[1,2]},"copy":{"name":"x","tags":[1,2]}""" +
                     ""","again":[{"name":"x","tags":[1,2]},"text","text"],"text":"keyed"}""", Json(yaml));
    }

    [Fact]
    public void Alias_OfARedefinedAnchor_MeansTheLastCompleteNode() =>
        Assert.Equal("""{"a":1,"b":[2],"c":[2]}""", Json("a: &x 1\nb: &x [2]\nc: *x"));

    [Theory]
    [InlineData("? [a, b]\n: 1")]
    [InlineData("? {a: b}\n: 1")]
    [InlineData("a: &x [1]\n? *x\n: 1")]
    [InlineData("list:\n  - a: 1\n    ? [k]\n    : 2")]
    public void MappingKey_ThatIsACollection_IsRefused(string yaml) =>
        Assert.Equal(YamlDocumentRefusal.MappingKey, Refusal(yaml));

    [Fact]
    public void AliasNodes_CountOnlyWhatAliasesAdd()
    {
        // The anchored sequence has 1,001 nodes; its alias is one node of the text, so each use adds 1,000.
        var anchored = "a: &x [" + string.Join(",", Enumerable.Repeat("1", 1000)) + "]\nb:\n";
        var most = (int)(YamlDocumentGuard.MaxAliasNodes / 1000);

        YamlDocumentGuard.EnsureWithinLimits(anchored + Uses(most));
        Assert.Equal(YamlDocumentRefusal.AliasExpansion, Refusal(anchored + Uses(most + 1)));

        static string Uses(int count) => string.Concat(Enumerable.Repeat("  - *x\n", count));
    }

    [Fact]
    public void AliasCharacters_CountOnlyWhatAliasesAdd()
    {
        const int length = 100_000;
        var most = (int)(YamlDocumentGuard.MaxAliasCharacters / length);

        YamlDocumentGuard.EnsureWithinLimits(YamlOutOfBoundsDocuments.RepeatedText(length, most));
        Assert.Equal(YamlDocumentRefusal.AliasExpansion, Refusal(YamlOutOfBoundsDocuments.RepeatedText(length, most + 1)));
    }

    [Fact]
    public void ManyScalarAliases_AreNotAnExpansion()
    {
        // What the serializers write for an object that is used by many entities.
        var yaml = "a: &x Model/Type\nb:\n" + string.Concat(Enumerable.Repeat("  - *x\n", 300_000));

        Assert.Equal(300_000, ((YamlSequenceNode)YamlDocumentGuard.Load(yaml).Documents[0].RootNode["b"]).Children.Count);
    }

    [Fact]
    public void LargeDocumentWithoutAliases_IsNotLimited()
    {
        var yaml = "a:\n" + string.Concat(Enumerable.Repeat("  - id: 1\n    value: text\n", 200_000));

        Assert.Equal(200_000, ((YamlSequenceNode)YamlDocumentGuard.Load(yaml).Documents[0].RootNode["a"]).Children.Count);
    }

    [Theory]
    [InlineData("a: [1")]
    [InlineData("a: 1\na: 2")]
    [InlineData("...\n?")]
    [InlineData("!!]")]
    public void MalformedText_IsAYamlException_ButNoRefusal(string yaml)
    {
        var exception = Assert.ThrowsAny<YamlException>(() => YamlDocumentGuard.Load(yaml));

        Assert.IsNotType<YamlDocumentRefusedException>(exception);
    }

    [Fact]
    public void Refusal_NamesThePosition_AndNeverTheText()
    {
        var exception = Assert.Throws<YamlDocumentRefusedException>(() =>
            YamlDocumentGuard.Load("password: hunter2\nhunter3: &hunter4\n  b: *hunter4"));

        Assert.Contains("line 3", exception.Message);
        Assert.DoesNotContain("hunter", exception.Message);
    }

    [Theory]
    [InlineData("a: &x\n  b: *x", YamlDocumentRefusal.Depth)]
    [InlineData("a: &x [*x, *x, *x]", YamlDocumentRefusal.Depth)]
    [InlineData("a: &x [[*x, 1, 2, 3], [*x, 1, 2, 3]]", YamlDocumentRefusal.Depth)]
    public void Tree_LoadedPastTheGuard_IsRefusedByTheConversion(string yaml, YamlDocumentRefusal refusal)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));

        var exception = Assert.Throws<YamlDocumentRefusedException>(() => stream.Documents[0].ToJsonNode());

        Assert.Equal(refusal, exception.Refusal);
    }

    [Fact]
    public void Tree_WhoseAliasesMultiplyTheNodes_IsRefusedByTheConversion()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(YamlOutOfBoundsDocuments.NestedAliases(levels: 12, width: 10)));

        var exception = Assert.Throws<YamlDocumentRefusedException>(() => stream.Documents[0].ToJsonNode());

        Assert.Equal(YamlDocumentRefusal.AliasExpansion, exception.Refusal);
    }

    public static TheoryData<string> CkReaders() => ["compiled model", "model config", "meta", "elements"];

    [Theory]
    [MemberData(nameof(CkReaders))]
    public async Task Reader_ChecksTheTextItDeserializes_WhateverItsValidatorDid(string reader)
    {
        var serializer = new CkYamlSerializer(FakeItEasy.A.Fake<ICkSchemaValidator>());
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(
            YamlOutOfBoundsDocuments.Create(YamlOutOfBoundsDocuments.RecursiveValue)));
        var result = new OperationResult();

        await Assert.ThrowsAsync<YamlDocumentRefusedException>(async () =>
        {
            switch (reader)
            {
                case "compiled model":
                    await serializer.DeserializeCompiledModelRootAsync(stream, "test", result);
                    break;
                case "model config":
                    await serializer.DeserializeModelConfigAsync(stream, "test", result);
                    break;
                case "meta":
                    await serializer.DeserializeMetaAsync(stream, "test", result);
                    break;
                default:
                    await serializer.DeserializeElementsAsync(stream, "test", result);
                    break;
            }
        });
    }

    [Fact]
    public void AliasNodes_CountOverAllDocumentsOfAText()
    {
        var document = "a: &x [" + string.Join(",", Enumerable.Repeat("1", 1000)) + "]\nb:\n" +
                       string.Concat(Enumerable.Repeat("  - *x\n", (int)(YamlDocumentGuard.MaxAliasNodes / 1000 / 2)));

        YamlDocumentGuard.EnsureWithinLimits(document + "---\n" + document);
        Assert.Equal(YamlDocumentRefusal.AliasExpansion, Refusal(string.Join("---\n", document, document, document)));
    }

    [Fact]
    public void EverySourceFileThatReadsYaml_UsesTheGuard()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "src", "ConstructionKit.Engine")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var separator = Path.DirectorySeparatorChar;
        var readers = Directory.EnumerateFiles(Path.Combine(directory.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}"))
            .Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f)))
            .Where(f => f.Text.Contains("new YamlStream(") || f.Text.Contains("new DeserializerBuilder("))
            .ToList();

        Assert.Contains(readers, r => r.Name == "RtYamlSerializer.cs");
        Assert.Equal(["YamlDocumentGuard.cs"], readers.Where(r => r.Text.Contains("new YamlStream(")).Select(r => r.Name));
        Assert.All(readers, r => Assert.Contains("YamlDocumentGuard", r.Text));
    }

    [Fact]
    public void Lint_StillFindsSecretsBehindAnAlias()
    {
        const string seed = """
            entities:
              - rtId: aaaa00000000000000000001
                ckTypeId: System/Entity
                attributes:
                  - id: System/Record
                    value: &r
                      attributes:
                        - id: System/Secret
                          value: something
              - rtId: aaaa00000000000000000002
                ckTypeId: System/Entity
                attributes:
                  - id: System/Record
                    value: *r
            """;
        var result = new OperationResult();

        var violations = BlueprintSeedSecretLint.Lint(YamlDocumentGuard.Load(seed), "seed.yaml",
            new HashSet<string> { "System/Secret-1" }, result);

        Assert.Equal(2, violations);
        Assert.All(result.Messages, m => Assert.Equal(BlueprintDraftValidationCodes.SeedSecretValue, m.MessageNumber));
    }
}
