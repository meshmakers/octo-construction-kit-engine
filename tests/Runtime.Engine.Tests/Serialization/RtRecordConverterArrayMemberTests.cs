using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.Serialization;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Serialization;

public class RtRecordConverterArrayMemberTests
{
    private const string ModelHeader = """
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - System
        entities:
          - rtId: 64a2b64c3da56d342f1c3880
            ckTypeId: System/AutoIncrement
            attributes:
              - id: System/AutoIncrement.Release
                value:
                  ckRecordId: System/NumberRangeRelease
                  attributes:
                    - id: System/NumberRangeRelease.StateAttribute
                      value: BillingDocumentState

        """;

    [Fact]
    public async Task DeserializeAsync_RecordWithBlockStringListMember_ReadsTheList()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.ReleasedValues
                          value:
                            - Released
                            - Sent
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        Assert.Equal("BillingDocumentState", releaseRecord.Attributes[0].Value);
        var releasedValues = Assert.IsType<List<object>>(releaseRecord.Attributes[1].Value);
        Assert.Equal(new object[] { "Released", "Sent" }, releasedValues);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithFlowStringListMember_ReadsTheList()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.ReleasedValues
                          value: [Released, Sent]
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        var releasedValues = Assert.IsType<List<object>>(releaseRecord.Attributes[1].Value);
        Assert.Equal(new object[] { "Released", "Sent" }, releasedValues);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithEmptyListMember_ReadsAnEmptyList()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.ReleasedValues
                          value: []
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        var releasedValues = Assert.IsType<List<object>>(releaseRecord.Attributes[1].Value);
        Assert.Empty(releasedValues);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithNestedRecordMember_ReadsTheNestedRecord()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.Nested
                          value:
                            ckRecordId: Test/InnerRecord
                            attributes:
                              - id: Test/InnerRecord.Designation
                                value: inner
                              - id: Test/InnerRecord.Tags
                                value:
                                  - first
                                  - second
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        var nestedRecord = Assert.IsType<RtRecordTcDto>(releaseRecord.Attributes[1].Value);
        Assert.Equal("Test/InnerRecord", nestedRecord.CkRecordId);
        Assert.Equal("inner", nestedRecord.Attributes[0].Value);
        var nestedTags = Assert.IsType<List<object>>(nestedRecord.Attributes[1].Value);
        Assert.Equal(new object[] { "first", "second" }, nestedTags);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithRecordArrayMember_ReadsEveryRecord()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.Steps
                          value:
                            - ckRecordId: Test/InnerRecord
                              attributes:
                                - id: Test/InnerRecord.Designation
                                  value: first
                            - ckRecordId: Test/InnerRecord
                              attributes:
                                - id: Test/InnerRecord.Designation
                                  value: second
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        var steps = Assert.IsType<List<object>>(releaseRecord.Attributes[1].Value);
        Assert.Collection(steps,
            step => Assert.Equal("first", Assert.IsType<RtRecordTcDto>(step).Attributes.Single().Value),
            step => Assert.Equal("second", Assert.IsType<RtRecordTcDto>(step).Attributes.Single().Value));
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithScalarMembers_KeepsScalarsAsStrings()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.Counter
                          value: 12345
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        Assert.Equal("12345", releaseRecord.Attributes[1].Value);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithEmptyPlainMember_ReadsNull()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.Nested
                          value:
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        Assert.Null(releaseRecord.Attributes[1].Value);
    }

    [Theory]
    [InlineData("~")]
    [InlineData("null")]
    [InlineData("Null")]
    [InlineData("NULL")]
    public async Task DeserializeAsync_RecordWithANullWordAsPlainText_KeepsTheText(string nullWord)
    {
        var yaml = ModelHeader + $"""
                        - id: System/NumberRangeRelease.Counter
                          value: {nullWord}
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        Assert.Equal(nullWord, releaseRecord.Attributes[1].Value);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("~")]
    [InlineData("Null")]
    [InlineData("NULL")]
    [InlineData("")]
    public async Task SerializeAsync_RecordWithATextThatLooksLikeNull_RoundTripsTheExactText(string text)
    {
        var releaseRecord = new RtRecordTcDto
        {
            CkRecordId = "System/NumberRangeRelease",
            Attributes =
            {
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.StateAttribute", Value = text }
            }
        };

        var readRecord = await RoundTripAsync(releaseRecord);

        Assert.Equal(text, readRecord.Attributes[0].Value);
    }

    [Fact]
    public async Task DeserializeAsync_RecordWithQuotedNullMember_KeepsTheText()
    {
        var yaml = ModelHeader + """
                        - id: System/NumberRangeRelease.Counter
                          value: "null"
            """;

        var releaseRecord = await DeserializeReleaseRecordAsync(yaml);

        Assert.Equal("null", releaseRecord.Attributes[1].Value);
    }

    [Fact]
    public async Task SerializeAsync_RecordWithNullRecordAndNullRecordArrayMembers_RoundTripsAsNull()
    {
        var releaseRecord = new RtRecordTcDto
        {
            CkRecordId = "System/NumberRangeRelease",
            Attributes =
            {
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.StateAttribute", Value = "BillingDocumentState" },
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.Nested", Value = null },
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.Steps", Value = null }
            }
        };

        var readRecord = await RoundTripAsync(releaseRecord);

        Assert.Equal("BillingDocumentState", readRecord.Attributes[0].Value);
        Assert.Null(readRecord.Attributes[1].Value);
        Assert.Null(readRecord.Attributes[2].Value);
    }

    [Fact]
    public async Task SerializeAsync_RecordWithListAndNestedRecordMembers_RoundTrips()
    {
        var releaseRecord = new RtRecordTcDto
        {
            CkRecordId = "System/NumberRangeRelease",
            Attributes =
            {
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.StateAttribute", Value = "BillingDocumentState" },
                new RtAttributeTcDto
                {
                    Id = "System/NumberRangeRelease.ReleasedValues", Value = new List<object> { "Released", "Sent" }
                },
                new RtAttributeTcDto { Id = "System/NumberRangeRelease.Nested", Value = CreateInnerRecord("inner") },
                new RtAttributeTcDto
                {
                    Id = "System/NumberRangeRelease.Steps",
                    Value = new List<object> { CreateInnerRecord("first"), CreateInnerRecord("second") }
                }
            }
        };

        var readRecord = await RoundTripAsync(releaseRecord);

        Assert.Equal("BillingDocumentState", readRecord.Attributes[0].Value);
        Assert.Equal(new object[] { "Released", "Sent" }, Assert.IsType<List<object>>(readRecord.Attributes[1].Value));
        Assert.Equal("inner", Assert.IsType<RtRecordTcDto>(readRecord.Attributes[2].Value).Attributes.Single().Value);
        var readSteps = Assert.IsType<List<object>>(readRecord.Attributes[3].Value);
        Assert.Collection(readSteps,
            step => Assert.Equal("first", Assert.IsType<RtRecordTcDto>(step).Attributes.Single().Value),
            step => Assert.Equal("second", Assert.IsType<RtRecordTcDto>(step).Attributes.Single().Value));
    }

    private static async Task<RtRecordTcDto> RoundTripAsync(RtRecordTcDto releaseRecord)
    {
        var rtYamlSerializer = new RtYamlSerializer(new RtSchemaValidator());
        var modelRoot = new RtModelRootTcDto
        {
            Dependencies = { new CkModelIdVersionRange("System-1.0.0") },
            Entities =
            {
                new RtEntityTcDto
                {
                    RtId = OctoObjectId.GenerateNewId(),
                    CkTypeId = "System/AutoIncrement",
                    Attributes = { new RtAttributeTcDto { Id = "System/AutoIncrement.Release", Value = releaseRecord } }
                }
            }
        };

        var stream = new MemoryStream();
        await using var streamWriter = new StreamWriter(stream);
        await rtYamlSerializer.SerializeAsync(streamWriter, modelRoot);
        await streamWriter.FlushAsync(TestContext.Current.CancellationToken);
        stream.Position = 0;
        var deserialized = await rtYamlSerializer.DeserializeAsync(stream, "round-trip", new OperationResult());

        return Assert.IsType<RtRecordTcDto>(deserialized.Entities[0].Attributes[0].Value);
    }

    private static RtRecordTcDto CreateInnerRecord(string designation) => new()
    {
        CkRecordId = "Test/InnerRecord",
        Attributes = { new RtAttributeTcDto { Id = "Test/InnerRecord.Designation", Value = designation } }
    };

    private static async Task<RtRecordTcDto> DeserializeReleaseRecordAsync(string yaml)
    {
        var rtYamlSerializer = new RtYamlSerializer(new RtSchemaValidator());
        var operationResult = new OperationResult();

        var rtModelRoot = await rtYamlSerializer.DeserializeAsync(yaml, "inline-seed", operationResult);

        Assert.False(operationResult.HasFatalErrors);
        var releaseAttribute = Assert.Single(rtModelRoot.Entities[0].Attributes);
        var releaseRecord = Assert.IsType<RtRecordTcDto>(releaseAttribute.Value);
        Assert.Equal(2, releaseRecord.Attributes.Count);
        return releaseRecord;
    }
}
