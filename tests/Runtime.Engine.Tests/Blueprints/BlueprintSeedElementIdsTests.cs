using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Blueprints;

/// <summary>
/// AB#6550 - <see cref="BlueprintSeedElementIds" /> is the one definition a seed guard and a later seed comparison use
/// to recognise a CK type or attribute in a blueprint seed, so both accept exactly the same ids.
/// </summary>
public class BlueprintSeedElementIdsTests
{
    private const string Model = "System.Communication";

    [Theory]
    [InlineData("System.Communication/GrantScope", true)]
    [InlineData("System.Communication-4.27.0/GrantScope", true)]
    [InlineData("System.Communication/GrantScope-1", true)]
    [InlineData("System.Communication-4.27.0/GrantScope-2", true)]
    [InlineData("System.Communication.Extra/GrantScope", false)]
    [InlineData("Shop/GrantScope", false)]
    [InlineData("System.Communication/GrantScopes", false)]
    [InlineData("system.communication/GrantScope", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsElement_Qualified_IgnoresVersionsOnly(string? ckId, bool expected)
    {
        Assert.Equal(expected, BlueprintSeedElementIds.IsElement(ckId, Model, "GrantScope"));
    }

    [Theory]
    [InlineData("GrantScope", true, true)]
    [InlineData("GrantScope-1", true, true)]
    [InlineData("GrantScope", false, false)]
    [InlineData("OtherAttribute", true, false)]
    public void IsElement_Unqualified_OnlyWhenAllowed(string ckId, bool allowUnqualified, bool expected)
    {
        Assert.Equal(expected, BlueprintSeedElementIds.IsElement(ckId, Model, "GrantScope", allowUnqualified));
    }

    [Fact]
    public void FindAttributes_FindsQualifiedAndVersionedIds()
    {
        var entity = Entity(("System.Communication/GrantedRoleNames", "x"), ("System.Communication-4.27.0/GrantScope", 1));

        var found = Assert.Single(BlueprintSeedElementIds.FindAttributes(entity, Model, "GrantScope"));
        Assert.Equal(1, found.Value);
    }

    [Fact]
    public void FindDuplicateAttributes_NamesAnAttributeSetTwiceUnderTwoVersions()
    {
        var entity = Entity(("System.Communication/GrantScope", 0), ("System.Communication-4.27.0/GrantScope", 1),
            ("System.Communication/GrantedRoleNames", "x"));

        Assert.Equal(["GrantScope"], BlueprintSeedElementIds.FindDuplicateAttributes(entity, Model));
        Assert.Equal(2, BlueprintSeedElementIds.FindAttributes(entity, Model, "GrantScope").Count);
    }

    [Fact]
    public void FindDuplicateAttributes_IgnoresSameNamedAttributesOfOtherModels()
    {
        var entity = Entity(("System.Communication/Name", "a"), ("System/Name", "b"));

        Assert.Empty(BlueprintSeedElementIds.FindDuplicateAttributes(entity, Model));
    }

    [Fact]
    public void IsType_MatchesTheVersionedTypeId()
    {
        var entity = new RtEntityTcDto { CkTypeId = new RtCkId<CkTypeId>("System.Communication-4.27.0/PipelineRoleGrant-1") };

        Assert.True(BlueprintSeedElementIds.IsType(entity, Model, "PipelineRoleGrant"));
        Assert.False(BlueprintSeedElementIds.IsType(entity, Model, "Adapter"));
    }

    private static RtEntityTcDto Entity(params (string Id, object Value)[] attributes)
    {
        var entity = new RtEntityTcDto { CkTypeId = new RtCkId<CkTypeId>("System.Communication/PipelineRoleGrant") };
        foreach (var (id, value) in attributes)
        {
            entity.Attributes.Add(new RtAttributeTcDto { Id = new RtCkId<CkAttributeId>(id), Value = value });
        }

        return entity;
    }

    [Fact]
    public void ReadStrings_TrimsAndDropsBlankEntries_ForListsJsonAndSingleText()
    {
        Assert.Equal(["A", "B"], BlueprintSeedElementIds.ReadStrings(new List<object?> { " A ", null, "", "B" }));
        Assert.Equal(["A", "B"], BlueprintSeedElementIds.ReadStrings(
            System.Text.Json.JsonDocument.Parse("[\"A\", \" \", \"B\"]").RootElement));
        Assert.Equal(["Only"], BlueprintSeedElementIds.ReadStrings(" Only "));
        Assert.Empty(BlueprintSeedElementIds.ReadStrings(null));
    }

    [Theory]
    [InlineData("UserManagement", true)]
    [InlineData(" usermanagement ", true)]
    [InlineData("TENANTADMIN", true)]
    [InlineData("BlueprintManagement", true)]
    [InlineData("ShopReader", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void PlatformRoleNames_IgnoreCaseAndWhiteSpace(string? name, bool expected)
    {
        Assert.Equal(expected, BlueprintPlatformRoleNames.Contains(name));
    }
}
