using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.TransportContainer;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Access;

/// <summary>
///     The stored client and API resource secret values (<c>System.Identity/Value</c>, member of the
///     records <c>Secret</c> and <c>UserToken</c>) never leave the platform through a generic read path, although their
///     declared access is ReadWrite. Writes stay possible; other attributes, and attributes named <c>Value</c> in other
///     models, are untouched.
/// </summary>
public class WithheldAttributeValuesTests
{
    private const string IdentityModel = "System.Identity-3.10.0";
    private const string Tenant = "tenant-a";

    private static readonly CkId<CkRecordId> SecretRecordId = new($"{IdentityModel}/Secret");

    [Fact]
    public void IdentityValue_IsWithheldFromReads_ButStaysWritable()
    {
        var value = Attr(IdentityModel, "Value");

        Assert.Equal(CkAttributeAccessDto.ReadWrite, value.Access);
        Assert.True(value.IsWithheldValue);
        Assert.False(value.IsReadableOutsideMethod);
        Assert.False(value.IsExposedInOutput);
        Assert.True(value.IsWritableOutsideMethod);
        Assert.True(WithheldAttributeValues.IsWithheld(value));
    }

    [Theory]
    [InlineData("System.Identity-3.10.0", "Description")]
    [InlineData("System.Identity-3.10.0", "SecretType")]
    [InlineData("System.Identity-3.10.0", "ExpirationDateTime")]
    [InlineData("System-2.10.0", "Value")]
    [InlineData("Industry.Energy-3.5.0", "Value")]
    [InlineData("System.IdentityExtra-1.0.0", "Value")]
    public void OtherAttributes_StayReadable(string model, string name)
    {
        var attribute = Attr(model, name);

        Assert.False(attribute.IsWithheldValue);
        Assert.True(attribute.IsReadableOutsideMethod);
        Assert.True(attribute.IsExposedInOutput);
    }

    [Theory]
    [InlineData("System.Identity-2.14.0/Value")]
    [InlineData("System.Identity-3.0.0/Value")]
    [InlineData("System.Identity-4.0.0/Value")]
    [InlineData("System-2.11.0/BlueprintBackup.SnapshotJson")]
    public void Matching_IgnoresTheModelVersion(string id)
    {
        Assert.True(WithheldAttributeValues.IsWithheld(new CkId<CkAttributeId>(id)));
    }

    [Fact]
    public void EveryListedAttributeId_IsWithheld_AndTheListDrivesTheCheck()
    {
        Assert.NotEmpty(WithheldAttributeValues.AttributeIds);
        foreach (var id in WithheldAttributeValues.AttributeIds)
        {
            var slash = id.IndexOf('/');
            var versioned = $"{id[..slash]}-3.10.0{id[slash..]}";
            Assert.True(WithheldAttributeValues.IsWithheld(new CkId<CkAttributeId>(versioned)), id);
        }

        Assert.Equal(["System.Identity/Value", "System/BlueprintBackup.SnapshotJson"], WithheldAttributeValues.AttributeIds);
    }

    [Fact]
    public void NullAndEmpty_AreNotWithheld()
    {
        Assert.False(WithheldAttributeValues.IsWithheld((CkId<CkAttributeId>?)null));
        Assert.False(WithheldAttributeValues.IsWithheld((CkTypeAttributeGraph?)null));
    }

    [Fact]
    public void HiddenAccess_StaysUnreadable_WhetherWithheldOrNot()
    {
        Assert.False(Attr("Test-1.0.0", "Token", CkAttributeAccessDto.Hidden).IsReadableOutsideMethod);
        Assert.False(Attr(IdentityModel, "Value", CkAttributeAccessDto.Hidden).IsReadableOutsideMethod);
    }

    /// <summary>
    ///     The RT export drops the withheld member of every exported record, also when the record-valued attribute itself
    ///     is not ownership <c>Secret</c> (defence in depth: Client.Secrets and ApiResource.Secrets are Secret today and
    ///     are skipped whole). Description and type stay in the export.
    /// </summary>
    [Fact]
    public void Export_DropsTheWithheldRecordMember_KeepsTheMetadata()
    {
        var secrets = Attr(IdentityModel, "Secrets", valueType: AttributeValueTypesDto.RecordArray, record: SecretRecordId,
            name: "ClientSecrets");
        var clientId = Attr(IdentityModel, "ClientId");
        var cache = A.Fake<ICkCacheService>();
        A.CallTo(() => cache.GetRtCkType(A<string>._, A<RtCkId<CkTypeId>>._)).Returns(ClientGraph(clientId, secrets));
        A.CallTo(() => cache.GetRtCkRecord(A<string>._, A<RtCkId<CkRecordId>>._)).Returns(SecretGraph());

        var entity = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>("System.Identity/Client")
        };
        entity.SetAttributeRawValue("ClientId", "c1");
        entity.SetAttributeRawValue("ClientSecrets", new List<object>
        {
            new RtRecord(SecretRecordId.ToRtCkId(), new Dictionary<string, object?>
            {
                ["Value"] = "stored-hash",
                ["Description"] = "d",
                ["Type"] = "SharedSecret"
            })
        });

        var dto = new RtEntityToTcDtoConverter(cache).Convert(Tenant, entity);

        Assert.Contains(dto.Attributes, a => a.Id.ElementId.Name == "ClientId");
        var exportedSecrets = dto.Attributes.Single(a => a.Id.ElementId.Name == "Secrets");
        var record = Assert.Single(((IEnumerable<object>)exportedSecrets.Value!).Cast<RtRecordTcDto>());
        var memberNames = record.Attributes.Select(a => a.Id.ElementId.Name).ToList();
        Assert.DoesNotContain("Value", memberNames);
        Assert.Contains("Description", memberNames);
        Assert.Contains("SecretType", memberNames);
    }

    /// <summary>
    ///     Stream-data archives and the MCP query guard (which uses <see cref="ArchiveHiddenColumnGuard" />) treat the
    ///     withheld value like a Hidden one: a column or path that reaches it, also as a whole record, is refused.
    /// </summary>
    [Theory]
    [InlineData("ClientSecrets.Value", "Value")]
    [InlineData("clientSecrets.value", "Value")]
    [InlineData("ClientSecrets[0].Value", "Value")]
    [InlineData("ClientSecrets[*].Value", "Value")]
    [InlineData("ClientSecrets", "ClientSecrets.Value")]
    [InlineData("ClientSecrets.Type", null)]
    [InlineData("ClientId", null)]
    public void ArchiveColumnGuard_ReachesTheWithheldValue(string path, string? expected)
    {
        var secrets = Attr(IdentityModel, "Secrets", valueType: AttributeValueTypesDto.RecordArray, record: SecretRecordId,
            name: "ClientSecrets");
        var client = ClientGraph(Attr(IdentityModel, "ClientId"), secrets);
        var cache = A.Fake<ICkCacheService>();
        A.CallTo(() => cache.GetRtCkType(Tenant, client.CkTypeId.ToRtCkId())).Returns(client);
        A.CallTo(() => cache.GetRtCkRecord(Tenant, SecretRecordId.ToRtCkId())).Returns(SecretGraph());

        Assert.Equal(expected,
            Meshmakers.Octo.Runtime.Engine.StreamData.ArchiveHiddenColumnGuard.FindHiddenAttribute(cache, Tenant,
                client.CkTypeId.ToRtCkId(), path));
    }

    private static CkTypeAttributeGraph Attr(string model, string attributeId, CkAttributeAccessDto? access = null,
        AttributeValueTypesDto valueType = AttributeValueTypesDto.String, CkId<CkRecordId>? record = null,
        string? name = null)
    {
        var id = new CkId<CkAttributeId>($"{model}/{attributeId}");
        var definition = new CkAttributeGraph(id,
            new CkAttributeDto { AttributeId = attributeId, ValueType = valueType, ValueCkRecordId = record });
        return new CkTypeAttributeGraph(id,
            new CkTypeAttributeDto
            {
                CkAttributeId = id, AttributeName = name ?? attributeId, IsOptional = true, Access = access
            },
            definition);
    }

    private static CkRecordGraph SecretGraph()
    {
        var attributes = new[]
        {
            Attr(IdentityModel, "Description"), Attr(IdentityModel, "ExpirationDateTime"), Attr(IdentityModel, "Value"),
            Attr(IdentityModel, "SecretType", name: "Type")
        };
        return new CkRecordGraph(SecretRecordId, isAbstract: false, isFinal: true, baseRecords: [],
            derivedFromCkRecordId: null, derivedRecords: [], definedAttributes: [],
            allAttributes: attributes.ToDictionary(a => a.CkAttributeId, a => a), description: "test");
    }

    private static CkTypeGraph ClientGraph(params CkTypeAttributeGraph[] attributes) => new(
        new CkId<CkTypeId>($"{IdentityModel}/Client"),
        isAbstract: false,
        isFinal: false,
        isCollectionRoot: false,
        baseTypes: Array.Empty<CkGraphTypeInheritance>(),
        derivedFromCkTypeId: null,
        definingCollectionRootCkTypeId: null,
        derivedTypes: Array.Empty<CkGraphTypeInheritance>(),
        definedAttributes: Array.Empty<CkTypeAttributeDto>(),
        allAttributes: attributes.ToDictionary(a => a.CkAttributeId, a => a),
        indexes: Array.Empty<CkTypeIndexDto>(),
        associations: new CkGraphDirectedAssociations(Array.Empty<CkTypeAssociationDto>()),
        description: "test",
        enableChangeStreamPreAndPostImages: false);
}
