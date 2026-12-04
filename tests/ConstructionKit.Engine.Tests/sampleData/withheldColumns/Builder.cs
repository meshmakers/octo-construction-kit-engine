using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.sampleData.withheldColumns;

/// <summary>
///     A minimal stand-in for System.Identity: the record <c>Secret</c> with the member <c>Value</c>
///     (<c>System.Identity/Value</c>, declared ReadWrite, withheld by <see cref="WithheldAttributeValues" />) and the type
///     <c>Client</c> with the record array <c>ClientSecrets</c>. Used to pin that the query column collector leaves the
///     withheld value out of the default columns and keeps the metadata.
/// </summary>
public class Builder
{
    private const string ModelName = "System.Identity";

    public static CkCompiledModelRoot Build()
    {
        return new CkCompiledModelRoot
        {
            ModelId = new CkModelId(ModelName, "3.10.0"),
            CkLanguage = 2,
            Dependencies = [new("System", "1.0.0")],
            Attributes =
            [
                new() { AttributeId = "ClientId", ValueType = AttributeValueTypesDto.String },
                new() { AttributeId = "Value", ValueType = AttributeValueTypesDto.String },
                new() { AttributeId = "SecretType", ValueType = AttributeValueTypesDto.String },
                new() { AttributeId = "Secrets", ValueType = AttributeValueTypesDto.RecordArray, ValueCkRecordId = $"{ModelName}/Secret" }
            ],
            Records =
            [
                new()
                {
                    RecordId = "Secret",
                    Attributes =
                    [
                        new() { CkAttributeId = $"{ModelName}/Value", AttributeName = "Value", IsOptional = true },
                        new() { CkAttributeId = $"{ModelName}/SecretType", AttributeName = "Type" }
                    ]
                }
            ],
            Types =
            [
                new()
                {
                    TypeId = "Client",
                    DerivedFromCkTypeId = "System/Entity",
                    Attributes =
                    [
                        new() { CkAttributeId = $"{ModelName}/ClientId", AttributeName = "ClientId" },
                        new() { CkAttributeId = $"{ModelName}/Secrets", AttributeName = "ClientSecrets", IsOptional = true }
                    ]
                }
            ]
        };
    }
}
