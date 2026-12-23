using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Tests.Shared;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Geospatial;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Blueprints;
using Meshmakers.Octo.Runtime.Engine.Serialization;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Serialization;

/// <summary>
///     AB#11729: every YAML reader of the runtime engine refuses a document outside the bounds of
///     <c>YamlDocumentGuard</c>, whatever its encoding. Each case runs with its own time and memory limit.
/// </summary>
[Collection(ChildProcessCollection.Name)]
public class RtYamlReaderBoundsTests
{
    private const string RuntimeModel = nameof(RuntimeModel);
    private const string RuntimeModelAttributeValue = nameof(RuntimeModelAttributeValue);
    private const string RuntimeModelText = nameof(RuntimeModelText);
    private const string BlueprintMigration = nameof(BlueprintMigration);
    private const string BlueprintMigrationFile = nameof(BlueprintMigrationFile);
    private const string BlueprintMigrationStream = nameof(BlueprintMigrationStream);
    private const string Geometry = nameof(Geometry);

    public static TheoryData<string, string, string> Cases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var entryPoint in new[] { RuntimeModel, RuntimeModelAttributeValue, BlueprintMigration, Geometry })
        {
            foreach (var document in YamlOutOfBoundsDocuments.All)
            {
                data.Add(entryPoint, document, YamlOutOfBoundsDocuments.Utf8);
            }
        }

        foreach (var entryPoint in new[]
                 {
                     RuntimeModel, RuntimeModelAttributeValue, RuntimeModelText, BlueprintMigration, BlueprintMigrationFile,
                     BlueprintMigrationStream, Geometry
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
        var outcome = await ChildProcessProbe.RunAsync(typeof(RtYamlReaderBoundsTests), nameof(Probe),
            $"{entryPoint}|{document}|{encoding}", TestContext.Current.CancellationToken);

        var expected = entryPoint switch
        {
            RuntimeModel or RuntimeModelAttributeValue or RuntimeModelText => "fatal finding 28",
            Geometry => nameof(YamlDocumentRefusedException),
            _ => nameof(InvalidOperationException)
        };
        Assert.Equal(expected, outcome);
    }

    [Fact]
    public async Task RuntimeModel_WithAnAliasedRecord_ReadsItAtEveryPlace()
    {
        const string yaml = """
            dependencies: [Sample1]
            entities:
              - rtId: 6512b932eec8b8e3b83e86ce
                ckTypeId: Sample1/SampleType1
                attributes:
                  - id: Sample1/Record
                    value: &r
                      ckRecordId: Sample1/SampleRecord
                      attributes:
                        - id: Sample1/Name
                          value: demo
              - rtId: 6512b932eec8b8e3b83e86cf
                ckTypeId: Sample1/SampleType1
                attributes:
                  - id: Sample1/Record
                    value: *r
            """;
        var result = new OperationResult();

        var model = await new RtYamlSerializer(new RtSchemaValidator()).DeserializeAsync(yaml, "test", result);

        Assert.Empty(result.Messages);
        Assert.Equal(2, model.Entities.Count);
        Assert.All(model.Entities, entity =>
        {
            var record = Assert.IsType<RtRecordTcDto>(Assert.Single(entity.Attributes).Value);
            Assert.Equal("demo", Assert.Single(record.Attributes).Value);
        });
    }

    [Fact]
    public async Task RuntimeModel_AtTheDeepestAllowedNesting_IsRead()
    {
        // Five levels down to the attribute, 94 in its value: 99.
        const int levels = 94;
        var yaml = "dependencies: [Sample1]\nentities:\n  - rtId: '000000000000000000000001'\n" +
                   "    ckTypeId: Sample1/SampleType1\n    attributes:\n      - id: Sample1/SampleAttribute\n" +
                   $"        value: {new string('[', levels)}text{new string(']', levels)}\n";
        var result = new OperationResult();

        var model = await new RtYamlSerializer(new RtSchemaValidator()).DeserializeAsync(yaml, "test", result);

        Assert.Empty(result.Messages);
        var value = Assert.Single(Assert.Single(model.Entities).Attributes).Value;
        for (var i = 0; i < levels; i++)
        {
            value = Assert.Single(Assert.IsAssignableFrom<System.Collections.IEnumerable>(value).Cast<object?>());
        }

        Assert.Equal("text", value);
    }

    [Fact]
    public async Task RuntimeModel_WithManyEntities_IsRead()
    {
        const int count = 30_000;
        var yaml = "dependencies: [Sample1]\nentities:\n" + string.Concat(Enumerable.Range(1, count).Select(i =>
            $"  - rtId: '{i:x24}'\n    ckTypeId: Sample1/SampleType1\n    attributes:\n" +
            $"      - id: Sample1/SampleAttribute\n        value: text {i}\n"));
        var result = new OperationResult();

        var model = await new RtYamlSerializer(new RtSchemaValidator()).DeserializeAsync(yaml, "test", result);

        Assert.Empty(result.Messages);
        Assert.Equal(count, model.Entities.Count);
        Assert.Equal($"text {count}", Assert.Single(model.Entities.Last().Attributes).Value);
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
        const string migration = "sourceVersion: 1.0.0\ntargetVersion: 1.0.1\n";
        var result = new OperationResult();
        var serializer = new RtYamlSerializer(new RtSchemaValidator());
        var file = Path.GetTempFileName();
        try
        {
            switch (entryPoint)
            {
                case RuntimeModel:
                    await serializer.DeserializeAsync(Bytes(yaml), "probe", result);
                    break;
                case RuntimeModelText:
                    await serializer.DeserializeAsync(Text(yaml), "probe", result);
                    break;
                case RuntimeModelAttributeValue:
                    // The document as the value of an entity's attribute, where the schema accepts any shape.
                    await serializer.DeserializeAsync(Bytes(
                        "entities:\n  - rtId: 6512b932eec8b8e3b83e86ce\n    ckTypeId: Sample1/SampleType1\n" +
                        "    attributes:\n      - id: Sample1/SampleAttribute\n        " +
                        yaml.Replace("probe:", "value:").Replace("\n", "\n        ")), "probe", result);
                    break;
                case BlueprintMigration:
                    new BlueprintMigrationParser().Parse(Text(migration + yaml));
                    break;
                case BlueprintMigrationFile:
                    await File.WriteAllBytesAsync(file, YamlOutOfBoundsDocuments.Encode(migration + yaml, encoding));
                    await new BlueprintMigrationParser().ParseAsync(file);
                    break;
                case BlueprintMigrationStream:
                    await new BlueprintMigrationParser().ParseAsync(Bytes(migration + yaml), "probe");
                    break;
                case Geometry:
                    new GeospatialYamlSerializer().Deserialize<Point>(Text(yaml));
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(entryPoint), entryPoint, null);
            }

            return "accepted";
        }
        catch (RuntimeModelParseException) when (result.HasFatalErrors)
        {
            return "fatal finding " + string.Join(", ", result.Messages.Select(m => m.MessageNumber));
        }
        catch (Exception e) when (e is InvalidOperationException or YamlDocumentRefusedException)
        {
            return e.GetType().Name;
        }
        finally
        {
            File.Delete(file);
        }

        MemoryStream Bytes(string text) => new(YamlOutOfBoundsDocuments.Encode(text, encoding));
        string Text(string text) => YamlOutOfBoundsDocuments.AsText(text, encoding);
    }
}
