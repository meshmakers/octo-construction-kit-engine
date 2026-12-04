using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Engine.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Engine.Resolvers;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.sampleData.systemFake;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.DependencyGraph;

public class CkTypeQueryColumnCollectorTests
{
    private static void FixModelGraph(CkModelGraph modelGraph)
    {
        foreach (var ckTypeGraph in modelGraph.Types.Values)
        {
            foreach (var ckTypeAttributeDto in ckTypeGraph.DefinedAttributes)
            {
                if (modelGraph.Attributes.TryGetValue(ckTypeAttributeDto.CkAttributeId, out var ckTypeAttributeGraph))
                {
                    ckTypeGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttributeGraph.CkAttributeId,
                        ckTypeAttributeDto,
                        ckTypeAttributeGraph));
                }
            }
        }

        foreach (var ckRecordGraph in modelGraph.Records.Values)
        {
            foreach (var ckTypeAttributeDto in ckRecordGraph.DefinedAttributes)
            {
                if (modelGraph.Attributes.TryGetValue(ckTypeAttributeDto.CkAttributeId, out var ckTypeAttributeGraph))
                {
                    ckRecordGraph.TryAddAttribute(new CkTypeAttributeGraph(ckTypeAttributeGraph.CkAttributeId,
                        ckTypeAttributeDto,
                        ckTypeAttributeGraph));
                }
            }
        }
    }

    [Fact]
    public void Simple_OK()
    {
        CkModelGraph modelGraph = new();
        modelGraph.AppendModel(Builder.Build());
        modelGraph.AppendModel(sampleData.sample1.Builder.Build());
        FixModelGraph(modelGraph);

        var ckTypeQueryColumnCollector = new CkTypeQueryColumnCollector(modelGraph);

        var result = ckTypeQueryColumnCollector.GetColumns("sample1/Demo1", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });
        Assert.Equal<object>(
            ["a", "b", "c", "rtId", "ckTypeId", "rtWellKnownName", "rtCreatedBy", "rtDisplayName", "rtDisplayDescription", "rtVersion", "rtCreationDateTime", "rtChangedDateTime"],
            result.Select(x => x.Path));
        Assert.Equal<object>(["A", "B", "C", "RtId", "CkTypeId", "RtWellKnownName", "RtCreatedBy", "RtDisplayName", "RtDisplayDescription", "RtVersion", "RtCreationDateTime",
            "RtChangedDateTime"], result.SelectMany(x => x.AccessPathList.Select(y => y.Value)));
    }

    [Fact]
    public void Records_OK()
    {
        CkModelGraph modelGraph = new();
        modelGraph.AppendModel(Builder.Build());
        modelGraph.AppendModel(sampleData.records2.Builder.Build());
        FixModelGraph(modelGraph);

        var ckTypeQueryColumnCollector = new CkTypeQueryColumnCollector(modelGraph);

        var result = ckTypeQueryColumnCollector.GetColumns("TestRecords/Demo1");
        Assert.Equal<object>(
        [
            "myAttributeA", "myAttributeB", "myAttributeC", "myRecord.myAttributeA", "myRecord.myAttributeB",
            "myRecord.myAttributeC", "rtId", "ckTypeId", "rtWellKnownName", "rtCreatedBy", "rtDisplayName", "rtDisplayDescription", "rtVersion", "rtCreationDateTime", "rtChangedDateTime"
        ], result.Select(x => x.Path));
        Assert.Equal<object>(
        [
            "MyAttributeA", "MyAttributeB", "MyAttributeC", "MyRecord", "MyAttributeA", "MyRecord", "MyAttributeB",
            "MyRecord", "MyAttributeC", "RtId", "CkTypeId", "RtWellKnownName", "RtCreatedBy", "RtDisplayName", "RtDisplayDescription", "RtVersion", "RtCreationDateTime",
            "RtChangedDateTime"
        ], result.SelectMany(x => x.AccessPathList.Select(y => y.Value)));
    }

    [Fact]
    public void RecordDescent_PreservesEnumIdOnNestedColumn()
    {
        CkModelGraph modelGraph = new();
        modelGraph.AppendModel(Builder.Build());
        modelGraph.AppendModel(sampleData.recordEnum.Builder.Build());
        FixModelGraph(modelGraph);

        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("TestRecordEnum/Demo1",
            new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        // The nested enum column (amount.unit shape) must report ValueType=Enum AND carry the
        // enum id so enum-name resolution can resolve it — record descent used to drop CkEnumId.
        var unit = result.Single(x => x.Path == "amount.unit");
        Assert.Equal(AttributeValueTypesDto.Enum, unit.ValueType);
        Assert.NotNull(unit.CkEnumId);
        Assert.Contains("UnitOfMeasure", unit.CkEnumId.ToString());

        // The sibling non-enum nested column stays a plain value column with no enum id.
        var value = result.Single(x => x.Path == "amount.value");
        Assert.Equal(AttributeValueTypesDto.Double, value.ValueType);
        Assert.Null(value.CkEnumId);
    }

    private static CkModelGraph BuildResolvedModelGraph(params CkCompiledModelRoot[] models)
    {
        CkModelGraph modelGraph = new();
        foreach (var model in models)
        {
            modelGraph.AppendModel(model);
        }

        FixModelGraph(modelGraph);

        var resolver = new InheritanceResolver(NullLogger<InheritanceResolver>.Instance);
        var result = new OperationResult();
        resolver.Resolve(modelGraph, new OriginFileResolver("TEST"), result);
        return modelGraph;
    }

    [Fact]
    public void MultiPath_BothPathsToSameTargetAreGenerated()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.multipath.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("MultiPath/Root");
        var paths = result.Select(x => x.Path).ToList();

        // Both paths through different intermediate types must reach Target's "name" attribute
        Assert.Contains("linkA.multiPathMiddle1->linkC.multiPathTarget->name", paths);
        Assert.Contains("linkB.multiPathMiddle2->linkC.multiPathTarget->name", paths);
    }

    [Fact]
    public void Description_PropagatedFromAttribute()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        var meterReading = result.Single(x => x.Path == "meterReading");
        Assert.Equal("Current meter reading value in kWh", meterReading.Description);

        var serialNumber = result.Single(x => x.Path == "serialNumber");
        Assert.Equal("Unique serial number of the device", serialNumber.Description);
    }

    [Fact]
    public void Description_SystemAttributes_AreNull()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        var systemColumns = new[] { "rtId", "ckTypeId", "rtWellKnownName", "rtCreatedBy", "rtDisplayName", "rtDisplayDescription", "rtVersion", "rtCreationDateTime", "rtChangedDateTime" };
        foreach (var sysCol in systemColumns)
        {
            var column = result.Single(x => x.Path == sysCol);
            Assert.Null(column.Description);
        }
    }

    [Fact]
    public void Description_AttributeWithoutDescription_IsNull()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        var status = result.Single(x => x.Path == "status");
        Assert.Null(status.Description);
    }

    [Fact]
    public void Description_RecordSubAttributes_Propagated()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        // Record sub-attributes should propagate description from the referenced attribute
        var city = result.Single(x => x.Path == "location.city");
        Assert.Equal("Unique serial number of the device", city.Description);

        var country = result.Single(x => x.Path == "location.country");
        Assert.Null(country.Description);
    }

    [Fact]
    public void MaxDepth_Zero_NoNavigationColumns()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var resultWithNav = collector.GetColumns("Described/Device");
        var resultWithMaxDepthZero = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { MaxDepth = 0 });
        var resultIgnoreNav = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        // MaxDepth=0 should yield same paths as IgnoreNavigationProperties=true
        Assert.Equal(resultIgnoreNav.Select(x => x.Path).OrderBy(x => x),
            resultWithMaxDepthZero.Select(x => x.Path).OrderBy(x => x));

        // But less or equal to full navigation
        Assert.True(resultWithMaxDepthZero.Count <= resultWithNav.Count);
    }

    [Fact]
    public void MaxDepth_One_OnlyFirstLevelNavigations()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var resultDepth1 = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { MaxDepth = 1 });
        var paths = resultDepth1.Select(x => x.Path).ToList();

        // First-level navigation columns should be present (parent.xxx->yyy)
        Assert.True(paths.Any(p => p.Contains("->")), "Expected at least one navigation column at depth 1");

        // But no second-level navigation (two -> separators)
        Assert.DoesNotContain(paths, p => p.Split("->").Length > 2);
    }

    [Fact]
    public void MaxDepth_Null_UnlimitedDepth()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var resultDefault = collector.GetColumns("Described/Device");
        var resultNullDepth = collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { MaxDepth = null });

        Assert.Equal(resultDefault.Select(x => x.Path).OrderBy(x => x),
            resultNullDepth.Select(x => x.Path).OrderBy(x => x));
    }

    [Fact]
    public void DefaultOptions_SameAsNoOptions()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var resultNull = collector.GetColumns("Described/Device");
        var resultDefault = collector.GetColumns("Described/Device", CkTypeQueryColumnOptions.Default);

        Assert.Equal(resultNull.Select(x => x.Path).OrderBy(x => x),
            resultDefault.Select(x => x.Path).OrderBy(x => x));
    }

    [Fact]
    public void NtoM_Outbound_GeneratesTotalCountAndExists()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document");
        var paths = result.Select(x => x.Path).ToList();

        // Outbound N:M association TransactionToDocument should generate totalCount and exists columns
        Assert.Contains(paths, p => p.Contains("transactions") && p.EndsWith("::totalCount"));
        Assert.Contains(paths, p => p.Contains("transactions") && p.EndsWith("::exists"));

        // Verify value types
        var totalCountCol = result.Single(x => x.Path.EndsWith("::totalCount") && x.Path.Contains("transactions"));
        Assert.Equal(AttributeValueTypesDto.Int64, totalCountCol.ValueType);
        Assert.NotNull(totalCountCol.AssociationTuple);
        Assert.Equal(MultiplicitiesDto.N, totalCountCol.AssociationTuple.Multiplicity);

        var existsCol = result.Single(x => x.Path.EndsWith("::exists") && x.Path.Contains("transactions"));
        Assert.Equal(AttributeValueTypesDto.Boolean, existsCol.ValueType);
        Assert.NotNull(existsCol.AssociationTuple);
    }

    [Fact]
    public void NtoM_Inbound_GeneratesTotalCountAndExists()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        // Transaction has an inbound N:M from Document (Documents)
        var result = collector.GetColumns("NToMTest/Transaction");
        var paths = result.Select(x => x.Path).ToList();

        Assert.Contains(paths, p => p.Contains("documents") && p.EndsWith("::totalCount"));
        Assert.Contains(paths, p => p.Contains("documents") && p.EndsWith("::exists"));
    }

    [Fact]
    public void NtoM_NoDuplicates_SingleColumnPerNavigationProperty()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document");

        // Should have exactly one totalCount and one exists per N:M navigation property
        var totalCountColumns = result.Where(x => x.Path.EndsWith("::totalCount")).ToList();
        var existsColumns = result.Where(x => x.Path.EndsWith("::exists")).ToList();

        // Document has 2 N:M navs: transactions (outbound) + relatesTo (from System/Entity)
        // Each should appear exactly once
        Assert.Equal(totalCountColumns.Select(x => x.Path).Distinct().Count(), totalCountColumns.Count);
        Assert.Equal(existsColumns.Select(x => x.Path).Distinct().Count(), existsColumns.Count);
    }

    [Fact]
    public void NtoM_OneToN_OnlyOutboundGeneratesColumns()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        // Category has outbound 1:N CategoryLink to Document (outbound multiplicity = N)
        var result = collector.GetColumns("NToMTest/Category");
        var paths = result.Select(x => x.Path).ToList();

        // 1:N outbound should generate totalCount/exists for the N side
        Assert.Contains(paths, p => p.Contains("items") && p.EndsWith("::totalCount"));
        Assert.Contains(paths, p => p.Contains("items") && p.EndsWith("::exists"));
    }

    [Fact]
    public void NtoM_IgnoreNavigationProperties_NoNtoMColumns()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document",
            new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });
        var paths = result.Select(x => x.Path).ToList();

        Assert.DoesNotContain(paths, p => p.Contains("::totalCount"));
        Assert.DoesNotContain(paths, p => p.Contains("::exists"));
    }

    [Fact]
    public void NtoM_PathFormat_UsesDoubleColonSeparator()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document");
        var nToMColumns = result.Where(x =>
            x.AssociationTuple is { Multiplicity: MultiplicitiesDto.N }).ToList();

        // All N:M columns must use :: separator (not ->)
        foreach (var col in nToMColumns)
        {
            Assert.Contains("::", col.Path);
            Assert.DoesNotContain("->", col.Path);
        }
    }

    [Fact]
    public void MaxColumns_Exceeded_ThrowsInsteadOfExploding()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        // A tiny budget must fail fast with a clear exception — this is the guard that turns a
        // combinatorial navigation explosion (dense cyclic association graphs) into an error
        // instead of a multi-gigabyte runaway allocation.
        var ex = Assert.Throws<DependencyGraphException>(() =>
            collector.GetColumns("Described/Device", new CkTypeQueryColumnOptions { MaxColumns = 3 }));
        Assert.Contains("exceeded the limit of 3", ex.Message);
    }

    [Fact]
    public void MaxColumns_Null_DisablesTheCap()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withDescriptions.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var resultDefault = collector.GetColumns("Described/Device");
        var resultUncapped = collector.GetColumns("Described/Device",
            new CkTypeQueryColumnOptions { MaxColumns = null });

        Assert.Equal(resultDefault.Select(x => x.Path).OrderBy(x => x),
            resultUncapped.Select(x => x.Path).OrderBy(x => x));
    }

    [Fact]
    public void RecordCycle_Detected_ThrowsInsteadOfStackOverflow()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.recordCycle.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var ex = Assert.Throws<DependencyGraphException>(() =>
            collector.GetColumns("TestRecordCycle/Demo1",
                new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true }));
        Assert.Contains("Cyclic record reference", ex.Message);
    }

    [Fact]
    public void NtoM_AccessPathList_ContainsNavigationAndTargetCkTypeId()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document");
        var totalCountCol = result.Single(x => x.Path.EndsWith("::totalCount") && x.Path.Contains("transactions"));

        var accessPath = totalCountCol.AccessPathList.ToList();
        Assert.Equal(2, accessPath.Count);
        Assert.Equal(PathType.Navigation, accessPath[0].Type);
        Assert.Equal("Transactions", accessPath[0].Value);
        Assert.Equal(PathType.TargetCkTypeId, accessPath[1].Type);
    }

    // AB#4323 — value navigation across inbound / N-multiplicity associations

    [Fact]
    public void Inbound_NtoM_TypeSegment_NamesReachedOriginSide()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        // Transaction has an inbound N:M from Document ("Documents"). The type segment must
        // name the REACHED origin side (Document) — before AB#4323 it carried the type the
        // navigation started from (Transaction itself).
        var result = collector.GetColumns("NToMTest/Transaction");
        var paths = result.Select(x => x.Path).ToList();

        Assert.Contains("documents.nToMTestDocument::totalCount", paths);
        Assert.Contains("documents.nToMTestDocument::exists", paths);
    }

    [Fact]
    public void ManyNavigations_Default_NoInboundOrNValueColumns()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var transactionPaths = collector.GetColumns("NToMTest/Transaction").Select(x => x.Path).ToList();
        var documentPaths = collector.GetColumns("NToMTest/Document").Select(x => x.Path).ToList();

        // Inbound value columns are opt-in
        Assert.DoesNotContain("documents.nToMTestDocument->name", transactionPaths);
        // Outbound N value columns are opt-in too
        Assert.DoesNotContain("transactions.nToMTestTransaction->amount", documentPaths);
    }

    [Fact]
    public void ManyNavigations_Inbound_ValueColumns_CarryAssociationTuple()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Transaction",
            new CkTypeQueryColumnOptions { IncludeManyNavigations = true });

        var nameColumn = result.Single(x => x.Path == "documents.nToMTestDocument->name");
        Assert.Equal(AttributeValueTypesDto.String, nameColumn.ValueType);
        Assert.NotNull(nameColumn.AssociationTuple);
        Assert.Equal(MultiplicitiesDto.N, nameColumn.AssociationTuple.Multiplicity);

        var accessPath = nameColumn.AccessPathList.ToList();
        Assert.Equal(PathType.Navigation, accessPath[0].Type);
        Assert.Equal(PathType.TargetCkTypeId, accessPath[1].Type);
        Assert.Equal(PathType.Attribute, accessPath[2].Type);
    }

    [Fact]
    public void ManyNavigations_OutboundN_ValueColumns_CarryAssociationTuple()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("NToMTest/Document",
            new CkTypeQueryColumnOptions { IncludeManyNavigations = true });

        var amountColumn = result.Single(x => x.Path == "transactions.nToMTestTransaction->amount");
        Assert.Equal(AttributeValueTypesDto.Double, amountColumn.ValueType);
        Assert.NotNull(amountColumn.AssociationTuple);
        Assert.Equal(MultiplicitiesDto.N, amountColumn.AssociationTuple.Multiplicity);
    }

    [Fact]
    public void ManyNavigations_InboundZeroOrOne_ValueColumns_Emitted()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.nToMAssociations.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        // Document has an inbound 0..1 "Category" (CategoryLink) — reached side is Category.
        var result = collector.GetColumns("NToMTest/Document",
            new CkTypeQueryColumnOptions { IncludeManyNavigations = true });

        Assert.Contains(result, x => x.Path == "category.nToMTestCategory->name");
    }

    // Hidden (CK v2 access) and Secret attributes are never default query columns - on the type, inside
    // records and record arrays, as a whole record and on navigation targets. ReadOnly and MethodOnly stay.

    private static readonly string[] RestrictedAttributeNames = ["PasswordHash", "Tags", "ApiKey", "Token", "Recovery"];

    [Fact]
    public void HiddenAndSecret_TypeColumns_ExactDefaultSet()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns("HiddenColumns/Account",
            new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true });

        Assert.Equal<object>(
        [
            "name", "email", "status", "profile.label", "credentials[0].label", "credentials[*].label",
            "rtId", "ckTypeId", "rtWellKnownName", "rtCreatedBy", "rtDisplayName", "rtDisplayDescription",
            "rtVersion", "rtCreationDateTime", "rtChangedDateTime"
        ], result.Select(x => x.Path));
    }

    /// <summary>
    ///     The stored client secret value (<c>System.Identity/Value</c>, declared ReadWrite) is withheld like a Hidden
    ///     attribute: it is no default column, the secret type and the client id stay.
    /// </summary>
    [Fact]
    public void WithheldIdentityValue_IsNoDefaultColumn_TheMetadataStays()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.withheldColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var paths = collector.GetColumns("System.Identity/Client",
            new CkTypeQueryColumnOptions { IgnoreNavigationProperties = true }).Select(x => x.Path).ToList();

        Assert.Contains("clientId", paths);
        Assert.Contains("clientSecrets[0].type", paths);
        Assert.Contains("clientSecrets[*].type", paths);
        Assert.DoesNotContain(paths, p => p.EndsWith(".value", StringComparison.Ordinal));
    }

    [Fact]
    public void HiddenAndSecret_TypeAttributes_AreOmitted_ReadOnlyAndMethodOnlyKept()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var paths = collector.GetColumns("HiddenColumns/Account").Select(x => x.Path).ToList();

        Assert.Contains("name", paths);
        Assert.Contains("email", paths); // ReadOnly
        Assert.Contains("status", paths); // MethodOnly is readable
        Assert.DoesNotContain("passwordHash", paths); // Hidden scalar
        Assert.DoesNotContain("tags[0]", paths); // Hidden array
        Assert.DoesNotContain("tags[*]", paths);
        Assert.DoesNotContain("apiKey", paths); // Secret
    }

    [Fact]
    public void HiddenAndSecret_RecordMembers_AreOmitted()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var paths = collector.GetColumns("HiddenColumns/Account").Select(x => x.Path).ToList();

        Assert.Contains("profile.label", paths);
        Assert.DoesNotContain("profile.token", paths); // Hidden record member
        Assert.DoesNotContain("profile.apiKey", paths); // Secret record member

        Assert.Contains("credentials[0].label", paths);
        Assert.Contains("credentials[*].label", paths);
        Assert.DoesNotContain("credentials[0].token", paths);
        Assert.DoesNotContain("credentials[*].token", paths);
        Assert.DoesNotContain("credentials[0].apiKey", paths);

        // A Hidden record attribute drops the whole record, readable members included.
        Assert.DoesNotContain(paths, p => p.StartsWith("recovery", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HiddenAttribute_OnNavigationTarget_IsOmitted()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var accountPaths = collector.GetColumns("HiddenColumns/Account").Select(x => x.Path).ToList();
        Assert.Contains("owner.hiddenColumnsOwner->name", accountPaths);
        Assert.DoesNotContain("owner.hiddenColumnsOwner->passwordHash", accountPaths);

        // Inbound N value columns (opt-in) follow the same rule.
        var ownerPaths = collector.GetColumns("HiddenColumns/Owner",
            new CkTypeQueryColumnOptions { IncludeManyNavigations = true }).Select(x => x.Path).ToList();
        Assert.Contains("ownedAccounts.hiddenColumnsAccount->name", ownerPaths);
        Assert.Contains("ownedAccounts.hiddenColumnsAccount->profile.label", ownerPaths);
        Assert.DoesNotContain("ownedAccounts.hiddenColumnsAccount->passwordHash", ownerPaths);
        Assert.DoesNotContain("ownedAccounts.hiddenColumnsAccount->profile.token", ownerPaths);
        Assert.DoesNotContain("passwordHash", ownerPaths);
    }

    [Theory]
    [InlineData("HiddenColumns/Account", false)]
    [InlineData("HiddenColumns/Account", true)]
    [InlineData("HiddenColumns/Owner", true)]
    public void HiddenAndSecret_NoAccessPathReachesARestrictedAttribute(string ckTypeId, bool includeManyNavigations)
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var result = collector.GetColumns(ckTypeId,
            new CkTypeQueryColumnOptions { IncludeManyNavigations = includeManyNavigations });

        Assert.NotEmpty(result);
        var offending = result
            .Where(c => c.AccessPathList.Any(t =>
                t.Type == PathType.Attribute && RestrictedAttributeNames.Contains(t.Value, StringComparer.Ordinal)))
            .Select(c => c.Path)
            .ToList();
        Assert.Empty(offending);
    }

    [Fact]
    public void HiddenAndSecret_GetColumnsByRtCkId_SameRule()
    {
        var modelGraph = BuildResolvedModelGraph(Builder.Build(), sampleData.hiddenColumns.Builder.Build());
        var collector = new CkTypeQueryColumnCollector(modelGraph);

        var byCkId = collector.GetColumns("HiddenColumns/Account").Select(x => x.Path).ToList();
        var byRtCkId = collector.GetColumnsByRtCkId(new RtCkId<CkTypeId>("HiddenColumns/Account"))
            .Select(x => x.Path).ToList();

        Assert.Equal(byCkId, byRtCkId);
        Assert.DoesNotContain("passwordHash", byRtCkId);
    }
}
