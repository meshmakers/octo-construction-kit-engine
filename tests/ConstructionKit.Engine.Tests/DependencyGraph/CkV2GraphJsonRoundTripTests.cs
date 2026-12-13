using System.Text;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Engine.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.CkV2;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.Resolvers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.DependencyGraph;

/// <summary>
///     CK v2 Phase 0 engine companion of the persistence round trip (contract 3.4): a resolved CK v2 graph survives
///     <c>ToCkCacheRoot</c> → cache JSON → <c>CkModelGraph(CkCacheRoot)</c> with every new graph property. Guards
///     the <c>[JsonConstructor]</c> of <c>CkTypeGraph</c> / <c>CkInterfaceGraph</c> and the init setter of
///     <c>CkTypeAttributeGraph.Access</c> (the isRuntimeState class of bug).
/// </summary>
public class CkV2GraphJsonRoundTripTests(ITestOutputHelper output) : CkV2ResolverTestBase(output)
{
    private static async Task<CkCacheService> RoundTripAsync(Engine.DependencyGraph.CkModelGraph graph)
    {
        var source = new CkCacheService(NullLogger<CkCacheService>.Instance);
        source.CreateTenant("source");
        source.LoadCkModelGraph("source", graph);
        using var stream = new MemoryStream();
        await source.SaveCacheAsync("source", stream);

        var target = new CkCacheService(NullLogger<CkCacheService>.Instance);
        target.CreateTenant("target");
        target.RestoreCache("target", Encoding.UTF8.GetString(stream.ToArray()));
        return target;
    }

    [Fact]
    public async Task ResolvedKitchenSinkGraph_SurvivesTheCacheJson()
    {
        var operationResult = new OperationResult();
        var graph = Resolve(Model(), operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        // Interfaces
        var named = cache.GetRtCkInterface("target", new RtCkId<CkInterfaceId>($"{M}/Named-1"));
        var original = graph.Interfaces[$"{M}/Named-1"];
        Assert.Equal(original.CkInterfaceId, named.CkInterfaceId);
        Assert.Equal(original.Description, named.Description);
        Assert.Equal(original.Attributes.Keys.OrderBy(k => k), named.Attributes.Keys.OrderBy(k => k));
        Assert.Equal(original.Attributes.Values.Select(a => (a.AttributeName, a.IsOptional, a.ValueType)).OrderBy(a => a.AttributeName),
            named.Attributes.Values.Select(a => (a.AttributeName, a.IsOptional, a.ValueType)).OrderBy(a => a.AttributeName));
        Assert.Equal(original.ImplementingTypes.OrderBy(t => t), named.ImplementingTypes.OrderBy(t => t));
        Assert.Equal(2, cache.GetRtCkInterfaces("target").Count);

        // Types: implements, methods, access
        var account = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account"));
        var originalAccount = graph.Types[$"{M}/Account"];
        Assert.Equal(originalAccount.DeclaredImplements, account.DeclaredImplements);
        Assert.Equal(originalAccount.AllImplementedInterfaces.OrderBy(i => i), account.AllImplementedInterfaces.OrderBy(i => i));
        Assert.Equal(originalAccount.DefinedMethods.Select(m => m.MethodId), account.DefinedMethods.Select(m => m.MethodId));
        Assert.Equal(originalAccount.AllMethods.Keys.OrderBy(k => k), account.AllMethods.Keys.OrderBy(k => k));
        var changePassword = account.AllMethods["ChangePassword-1"];
        Assert.Equal(originalAccount.AllMethods["ChangePassword-1"].DeclaringCkTypeId, changePassword.DeclaringCkTypeId);
        CkV2Assert.MethodsEqual(sampleData.ckv2KitchenSink.Builder.FullMethod(), changePassword.Definition);
        Assert.Equal(CkMethodKindDto.Static, account.AllMethods["Lock-1"].Definition.Kind);

        foreach (var (name, access) in new[]
                 {
                     ("Name", CkAttributeAccessDto.ReadWrite), ("Status", CkAttributeAccessDto.MethodOnly),
                     ("Serial", CkAttributeAccessDto.ReadOnly), ("PasswordHash", CkAttributeAccessDto.Hidden)
                 })
        {
            Assert.Equal(access, account.AllAttributesByName[name].Access);
        }

        var address = cache.GetRtCkRecord("target", new RtCkId<CkRecordId>($"{M}/Address"));
        Assert.Equal(CkAttributeAccessDto.Hidden, address.AllAttributesByName["City"].Access);

        // Model properties carry ckLanguage.
        var cacheRoot = graph.ToCkCacheRoot();
        Assert.Equal(2, cacheRoot.Models.Single(m => m.ModelId.Name == M).CkLanguage);
    }

    [Fact]
    public async Task AsyncMode_SurvivesTheCacheJson_AndDefaultMethodsCarryNoModeKey()
    {
        var model = Model();
        Type(model, "Tag").Methods =
        [
            new() { MethodId = "Export-1", Execution = new() { TimeoutSeconds = 20, Mode = CkMethodModes.Async, Idempotent = true } }
        ];
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var export = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Tag")).AllMethods["Export-1"];
        Assert.Equal(CkMethodModes.Async, export.Mode);
        Assert.True(export.IsAsync);
        Assert.True(export.Definition.Execution!.Idempotent);
        Assert.Equal(20, export.TimeoutSeconds);
        var changePassword = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account")).AllMethods["ChangePassword-1"];
        Assert.Equal(CkMethodModes.Sync, changePassword.Mode);

        // A model that does not use the key writes none into the cache JSON.
        var plainSource = new CkCacheService(NullLogger<CkCacheService>.Instance);
        plainSource.CreateTenant("plain");
        plainSource.LoadCkModelGraph("plain", Resolve(Model(), new OperationResult()));
        using var stream = new MemoryStream();
        await plainSource.SaveCacheAsync("plain", stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());
        // (The kitchen sink has a parameter named 'mode', so the check looks for the execution values.)
        Assert.DoesNotContain("\"mode\":\"sync\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"mode\":\"async\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"isAsync\"", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PipelineHandler_SurvivesTheCacheJson_AndDefaultMethodsCarryNoHandlerKey()
    {
        var model = Model();
        Type(model, "Tag").Methods =
        [
            new() { MethodId = "Ping-1", Execution = new() { TimeoutSeconds = 120, Handler = CkMethodHandlers.Pipeline } }
        ];
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var ping = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Tag")).AllMethods["Ping-1"];
        Assert.Equal(CkMethodHandlers.Pipeline, ping.Handler);
        Assert.Equal(120, ping.TimeoutSeconds);
        var changePassword = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account")).AllMethods["ChangePassword-1"];
        Assert.Equal(CkMethodHandlers.Service, changePassword.Handler);

        // A model that does not use the key writes none into the cache JSON.
        var plainSource = new CkCacheService(NullLogger<CkCacheService>.Instance);
        plainSource.CreateTenant("plain");
        plainSource.LoadCkModelGraph("plain", Resolve(Model(), new OperationResult()));
        using var stream = new MemoryStream();
        await plainSource.SaveCacheAsync("plain", stream);
        Assert.DoesNotContain("\"handler\"", Encoding.UTF8.GetString(stream.ToArray()), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReplacesGenericCreate_SurvivesTheCacheJson_AndDefaultMethodsCarryNoKey()
    {
        var model = Model();
        Type(model, "Account").Methods!.Single(m => m.MethodId == "Lock-1").ReplacesGenericCreate = true;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var account = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account"));
        Assert.True(account.AllMethods["Lock-1"].ReplacesGenericCreate);
        Assert.False(account.AllMethods["Unlock-1"].ReplacesGenericCreate);

        // A model that does not use the key writes none into the cache JSON.
        var plainSource = new CkCacheService(NullLogger<CkCacheService>.Instance);
        plainSource.CreateTenant("plain");
        plainSource.LoadCkModelGraph("plain", Resolve(Model(), new OperationResult()));
        using var stream = new MemoryStream();
        await plainSource.SaveCacheAsync("plain", stream);
        Assert.DoesNotContain("replacesGenericCreate", Encoding.UTF8.GetString(stream.ToArray()),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CallerKeys_SurviveTheCacheJson_AndAreNotWrittenWhenFalse()
    {
        var model = Model();
        Type(model, "Account").Methods!.Single(m => m.MethodId == "Lock-1").Authorization =
            new CkMethodAuthorizationDto { Roles = ["TenantManagement"], AllowParentTenantAdministration = true };
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "Unlock-1").Authorization =
            new CkMethodAuthorizationDto { AnyTenantCaller = true };
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var methods = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account")).AllMethods;
        Assert.True(methods["Lock-1"].AllowParentTenantAdministration);
        Assert.False(methods["Lock-1"].AnyTenantCaller);
        Assert.True(methods["Unlock-1"].AnyTenantCaller);
        Assert.False(methods["Unlock-1"].AllowParentTenantAdministration);

        // A model that does not use the keys writes none into the cache JSON.
        var plainSource = new CkCacheService(NullLogger<CkCacheService>.Instance);
        plainSource.CreateTenant("plain");
        plainSource.LoadCkModelGraph("plain", Resolve(Model(), new OperationResult()));
        using var stream = new MemoryStream();
        await plainSource.SaveCacheAsync("plain", stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());
        Assert.DoesNotContain("allowParentTenantAdministration", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("anyTenantCaller", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DataAccess_SurvivesTheCacheJson_AndOmittedMeansWriteWithoutAKey()
    {
        var model = Model();
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!.DataAccess =
            CkMethodDataAccessDto.Read;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var account = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account"));
        Assert.Equal(CkMethodDataAccessDto.Read, account.AllMethods["ChangePassword-1"].DataAccess);
        Assert.Equal(CkMethodDataAccessDto.Read, account.AllMethods["ChangePassword-1"].Definition.Authorization!.DataAccess);
        // Omitted = Write: no authorization block at all, and a block without the key.
        Assert.Equal(CkMethodDataAccessDto.Write, account.AllMethods["Unlock-1"].DataAccess);

        // A model that does not use the key writes none into the cache JSON.
        var plainSource = new CkCacheService(NullLogger<CkCacheService>.Instance);
        plainSource.CreateTenant("plain");
        plainSource.LoadCkModelGraph("plain", Resolve(Model(), new OperationResult()));
        using var stream = new MemoryStream();
        await plainSource.SaveCacheAsync("plain", stream);
        Assert.DoesNotContain("dataAccess", Encoding.UTF8.GetString(stream.ToArray()), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(CkMethodDataAccessDto.Write,
            plainSource.GetRtCkType("plain", new RtCkId<CkTypeId>($"{M}/Account")).AllMethods["ChangePassword-1"].DataAccess);
    }

    [Fact]
    public async Task SensitiveResult_SurvivesTheCacheJson_AndDefaultMethodsCarryNoKey()
    {
        var model = Model();
        // ChangePassword-1 of the kitchen sink returns a record; the marker covers the whole result.
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Result!.Sensitive = true;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var account = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account"));
        Assert.True(account.AllMethods["ChangePassword-1"].Definition.Result!.Sensitive);
        Assert.True(account.AllMethods["ChangePassword-1"].HasSensitiveResult);
        Assert.False(account.AllMethods["Unlock-1"].HasSensitiveResult);

        // A result that is not sensitive writes no 'sensitive' member (cache JSON and compiled JSON stay as before).
        var plainResult = new CkMethodResultDto { ValueType = AttributeValueTypesDto.String };
        Assert.DoesNotContain("sensitive", System.Text.Json.JsonSerializer.Serialize(plainResult),
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"Sensitive\":true", System.Text.Json.JsonSerializer.Serialize(
            new CkMethodResultDto { ValueType = AttributeValueTypesDto.String, Sensitive = true }));
    }

    [Fact]
    public async Task V1Graph_CacheJsonHasNoCkV2Keys_AndRestoresDefaults()
    {
        var operationResult = new OperationResult();
        var graph = Resolve(sampleData.sample1.Builder.Build(), operationResult);
        Assert.Empty(operationResult.Messages);

        var source = new CkCacheService(NullLogger<CkCacheService>.Instance);
        source.CreateTenant("source");
        source.LoadCkModelGraph("source", graph);
        using var stream = new MemoryStream();
        await source.SaveCacheAsync("source", stream);
        var json = Encoding.UTF8.GetString(stream.ToArray());

        foreach (var key in new[] { "\"interfaces\"", "\"declaredImplements\"", "\"allImplementedInterfaces\"",
                     "\"definedMethods\"", "\"allMethods\"", "\"access\"", "\"ckLanguage\"", "\"visibility\"", "\"derivable\"",
                     "\"securitySensitive\"" })
        {
            Assert.DoesNotContain(key, json);
        }

        var cache = await RoundTripAsync(graph);
        var demo3 = cache.GetRtCkType("target", new RtCkId<CkTypeId>("sample1/Demo3"));
        Assert.Empty(demo3.AllImplementedInterfaces);
        Assert.Empty(demo3.AllMethods);
        Assert.All(demo3.AllAttributes.Values, a => Assert.Equal(CkAttributeAccessDto.ReadWrite, a.Access));
        Assert.Empty(cache.GetRtCkInterfaces("target"));
        Assert.Equal(CkVisibilityDto.Public, demo3.Visibility);
        Assert.Equal(CkDerivableDto.Any, demo3.Derivable);
    }

    [Fact]
    public async Task V2Modifiers_SurviveTheCacheJson()
    {
        // F1.1-S4 (AB#5907): effective visibility / derivable, including the v2 derivable default (Model).
        var model = Model();
        Type(model, "Tag").Visibility = CkVisibilityDto.Internal;
        Type(model, "Tag").Derivable = CkDerivableDto.Any;
        model.Records!.Single().Visibility = CkVisibilityDto.Internal;
        model.Enums!.Single().Visibility = CkVisibilityDto.Internal;
        model.Attributes!.Single(a => a.AttributeId == "PasswordHash").Visibility = CkVisibilityDto.Internal;
        model.Interfaces!.Single(i => i.InterfaceId == "Named-1").Visibility = CkVisibilityDto.Internal;
        var method = Type(model, "Account").Methods![0];
        method.Visibility = CkVisibilityDto.Internal;
        // AB#6334 (129): the referrers of the internal elements are internal, too.
        Type(model, "Principal").Visibility = CkVisibilityDto.Internal;
        Type(model, "Account").Visibility = CkVisibilityDto.Internal;
        model.Attributes!.Single(a => a.ValueCkRecordId != null).Visibility = CkVisibilityDto.Internal;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        var tag = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Tag"));
        Assert.Equal(CkVisibilityDto.Internal, tag.Visibility);
        Assert.Equal(CkDerivableDto.Any, tag.Derivable);
        var account = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Account"));
        Assert.Equal(CkVisibilityDto.Internal, account.Visibility);
        Assert.Equal(CkDerivableDto.Model, account.Derivable);
        Assert.Equal(CkVisibilityDto.Internal, account.AllMethods[method.MethodId.ToString()].Visibility);
        var address = cache.GetRtCkRecord("target", new RtCkId<CkRecordId>($"{M}/Address"));
        Assert.Equal(CkVisibilityDto.Internal, address.Visibility);
        Assert.Equal(CkDerivableDto.Model, address.Derivable);
        Assert.Equal(CkVisibilityDto.Internal, cache.GetRtCkEnum("target", new RtCkId<CkEnumId>($"{M}/Mode")).Visibility);
        Assert.Equal(CkVisibilityDto.Internal,
            cache.GetRtCkAttribute("target", new RtCkId<CkAttributeId>($"{M}/PasswordHash")).Visibility);
        Assert.Equal(CkVisibilityDto.Public,
            cache.GetRtCkAttribute("target", new RtCkId<CkAttributeId>($"{M}/Name")).Visibility);
        Assert.Equal(CkVisibilityDto.Internal,
            cache.GetRtCkInterface("target", new RtCkId<CkInterfaceId>($"{M}/Named-1")).Visibility);
    }

    [Fact]
    public async Task SecuritySensitive_SurvivesTheCacheJson()
    {
        // AB#6269
        var model = Model();
        model.Attributes!.Single(a => a.AttributeId == "PasswordHash").SecuritySensitive = true;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        Assert.True(cache.GetRtCkAttribute("target", new RtCkId<CkAttributeId>($"{M}/PasswordHash")).SecuritySensitive);
        Assert.False(cache.GetRtCkAttribute("target", new RtCkId<CkAttributeId>($"{M}/Name")).SecuritySensitive);
    }

    [Fact]
    public async Task V2AssociationRoleVisibility_SurvivesTheCacheJson()
    {
        var model = sampleData.sample1.Builder.Build();
        model.CkLanguage = 2;
        model.AssociationRoles!.Single().Visibility = CkVisibilityDto.Internal;
        // AB#6334 (129): the type that uses the internal role must be internal, too.
        model.Types!.Single(t => t.TypeId == "Demo3").Visibility = CkVisibilityDto.Internal;
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.Empty(operationResult.Messages);

        var cache = await RoundTripAsync(graph);

        Assert.Equal(CkVisibilityDto.Internal,
            cache.GetRtCkAssociationRole("target", new RtCkId<CkAssociationRoleId>("sample1/Related")).Visibility);
    }

    [Fact]
    public async Task InterfaceCompletion_SurvivesTheCacheJson()
    {
        // F1.1-S5 (AB#5908)
        var model = Model();
        model.Interfaces!.Add(new CkInterfaceDto
        {
            InterfaceId = "Labeled-1", Extends = [$"{M}/Named-1"], Deprecated = true,
            Associations =
            [
                new() { CkRoleId = "System/ParentChild", TargetCkInterfaceId = $"{M}/Named-1", Multiplicity = MultiplicitiesDto.N, IsOptional = true }
            ],
            Methods = [new() { MethodId = "Relabel-1", Kind = CkMethodKindDto.Static }]
        });
        Type(model, "Tag").Implements = [$"{M}/Labeled-1"];
        Type(model, "Tag").Associations =
            [new() { CkRoleId = "System/ParentChild", TargetCkTypeId = "System/Entity", TargetCkInterfaceId = $"{M}/Named-1" }];
        var operationResult = new OperationResult();
        var graph = Resolve(model, operationResult);
        Assert.All(operationResult.Messages, m => Assert.Equal(124, m.MessageNumber)); // Labeled-1 is deprecated

        var cache = await RoundTripAsync(graph);

        var labeled = cache.GetRtCkInterface("target", new RtCkId<CkInterfaceId>($"{M}/Labeled-1"));
        var original = graph.Interfaces[$"{M}/Labeled-1"];
        Assert.True(labeled.Deprecated);
        Assert.Equal(original.DeclaredExtends, labeled.DeclaredExtends);
        Assert.Equal(original.AllExtendedInterfaces, labeled.AllExtendedInterfaces);
        Assert.Equal(original.AllAttributes.Keys.OrderBy(k => k), labeled.AllAttributes.Keys.OrderBy(k => k));
        Assert.Empty(labeled.Attributes);
        var association = Assert.Single(labeled.AllAssociations);
        Assert.Equal(original.AllAssociations[0].DeclaringCkInterfaceId, association.DeclaringCkInterfaceId);
        Assert.Equal(MultiplicitiesDto.N, association.Definition.Multiplicity);
        Assert.True(association.Definition.IsOptional);
        Assert.Equal(original.AllAssociations[0].Definition.TargetCkInterfaceId, association.Definition.TargetCkInterfaceId);
        Assert.Equal(CkMethodKindDto.Static, labeled.AllMethods["Relabel-1"].Definition.Kind);
        Assert.Equal(labeled.CkInterfaceId, labeled.AllMethods["Relabel-1"].DeclaringCkInterfaceId);
        Assert.Single(labeled.DefinedMethods);

        var tag = cache.GetRtCkType("target", new RtCkId<CkTypeId>($"{M}/Tag"));
        Assert.Contains(tag.AllImplementedInterfaces, i => i.ElementId.FullName == "Named-1");
        var outbound = tag.Associations.Out.Owned.Single(a => a.TargetCkInterfaceId != null);
        Assert.Equal(graph.Types[$"{M}/Tag"].Associations.Out.Owned.Single(a => a.TargetCkInterfaceId != null).TargetCkInterfaceId,
            outbound.TargetCkInterfaceId);
        Assert.Contains(cache.GetRtCkInterface("target", new RtCkId<CkInterfaceId>($"{M}/Named-1")).ImplementingTypes,
            t => t == tag.CkTypeId);
    }

    [Fact]
    public async Task V1Graph_CacheJsonHasNoTargetCkInterfaceId()
    {
        var operationResult = new OperationResult();
        var graph = Resolve(sampleData.sample1.Builder.Build(), operationResult);
        Assert.Empty(operationResult.Messages);

        var source = new CkCacheService(NullLogger<CkCacheService>.Instance);
        source.CreateTenant("source");
        source.LoadCkModelGraph("source", graph);
        using var stream = new MemoryStream();
        await source.SaveCacheAsync("source", stream);

        Assert.DoesNotContain("targetCkInterfaceId", Encoding.UTF8.GetString(stream.ToArray()));
    }
}
