using System.Reflection;
using System.Reflection.Emit;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Engine.Tests.Resolvers;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;

namespace Meshmakers.Octo.ConstructionKit.Engine.Tests.Versioning;

/// <summary>
///     F1.1-S6 (AB#5909): <c>minEngineVersion</c> of compiled models and message 126.
/// </summary>
public class CkEngineVersionTests(ITestOutputHelper output) : CkV2ResolverTestBase(output)
{
    [Theory]
    [InlineData(null, "3.4.0", true)]
    [InlineData("3.4.0", "3.4.0", true)]
    [InlineData("3.4.0", "3.4.149", true)]
    [InlineData("3.4.0", "999.0.0", true)]
    [InlineData("3.5.0", "3.4.149", false)]
    [InlineData("3.4.150", "3.4.149", false)]
    [InlineData("not-a-version", "3.4.0", false)]
    // AB#6390: the CK v2 minimum is patch-exact 3.5.1.
    [InlineData("3.5.1", "3.4.149", false)]
    [InlineData("3.5.1", "3.5.0", false)]
    [InlineData("3.5.1", "3.5.1", true)]
    [InlineData("3.5.1", "3.5.2", true)]
    [InlineData("3.5.1", "3.6.0", true)]
    [InlineData("3.5.1", "999.0.0", true)]
    [InlineData("1000.0.0", "999.0.0", false)]
    // Main line (< 1.0) skips the check by rule, even for a model that requires far more.
    [InlineData("3.5.1", "0.1.0", true)]
    [InlineData("1000.0.0", "0.1.0", true)]
    public void IsSatisfiedBy(string? minEngineVersion, string engineVersion, bool expected)
    {
        Assert.Equal(expected, CkEngineVersion.IsSatisfiedBy(minEngineVersion, Version.Parse(engineVersion)));
    }

    [Fact]
    public void UnknownEngineVersion_SkipsTheCheck()
    {
        Assert.True(CkEngineVersion.IsSatisfiedBy("1000.0.0", null));
    }

    [Fact]
    public void RequiredMinEngineVersion_OnlyForCkV2AndRangeRetainingOutput()
    {
        var v1 = sampleData.sample1.Builder.Build();
        Assert.Null(CkEngineVersion.GetRequiredMinEngineVersion(v1));

        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(Model()));

        var rangeRetaining = sampleData.sample1.Builder.Build();
        rangeRetaining.DependencyRanges = [];
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(rangeRetaining));
    }

    [Fact]
    public void Code126_ModelRequiresANewerEngine()
    {
        // Pin the running engine: DebugL is 999.0.0, CI 0.1.* (check skipped), release builds 3.x (AB#6274).
        using var _ = CkEngineVersion.OverrideCurrentForTests(new Version(3, 4, 149));
        var model = Model();
        model.MinEngineVersion = "1000.0.0";

        var message = Assert.Single(ResolveExpectingOnly(model, 126));

        Assert.Contains("1000.0.0", message.MessageText);
    }

    [Fact]
    public void CurrentEngine_ReadsCkV2Models()
    {
        var model = Model();
        model.MinEngineVersion = CkEngineVersion.CkV2MinEngineVersion;

        ResolveExpectingNoMessages(model);
    }

    [Fact]
    public void CheckModel_ReportsTheRunningVersion()
    {
        var model = Model();
        model.MinEngineVersion = "3.5.0";
        var operationResult = new OperationResult();

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, new Version(3, 4, 149)));

        var message = Assert.Single(operationResult.Messages);
        Assert.Equal(126, message.MessageNumber);
        Assert.Contains("3.4.149", message.MessageText);
        Assert.True(CkEngineVersion.CheckModel(new CkCompiledModelRoot { ModelId = model.ModelId }, "loc",
            new OperationResult(), new Version(0, 0, 1)));
    }

    [Fact]
    public void CkV2MinEngineVersion_Is351()
    {
        Assert.Equal("3.5.1", CkEngineVersion.CkV2MinEngineVersion);
    }

    [Theory]
    [InlineData("3.4.149", false)]
    [InlineData("3.5.0", false)]
    [InlineData("3.5.1", true)]
    [InlineData("3.5.2", true)]
    [InlineData("3.6.0", true)]
    [InlineData("999.0.0", true)]
    [InlineData("0.1.2610", true)] // main-line rule: major < 1 skips the check
    public void Code126_ForACkV2Model_ByRunningEngine(string engine, bool accepted)
    {
        using var _ = CkEngineVersion.OverrideCurrentForTests(Version.Parse(engine));
        var model = Model();
        model.MinEngineVersion = CkEngineVersion.CkV2MinEngineVersion;

        if (accepted)
        {
            ResolveExpectingNoMessages(model);
            return;
        }

        var message = Assert.Single(ResolveExpectingOnly(model, 126));
        Assert.Contains("3.5.1", message.MessageText);
        Assert.Contains(Version.Parse(engine).ToString(3), message.MessageText);
    }

    [Theory]
    [InlineData("3.5.2.0", "3.5.2")]
    [InlineData("3.5.2", "3.5.2")]
    [InlineData("3.5.2-rc1", "3.5.2")]
    [InlineData("3.5.2.0+0123abc", "3.5.2")]
    [InlineData("3.5.2.7-feature-x+0123abc", "3.5.2")]
    [InlineData("0.1.2610.9010", "0.1.2610")]
    [InlineData("3.5", "3.5.0")]
    [InlineData("not-a-version", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TryParseEngineVersion(string? text, string? expected)
    {
        Assert.Equal(expected, CkEngineVersion.TryParseEngineVersion(text)?.ToString());
    }

    [Fact]
    public void ReadRunningVersion_IsPatchExact_AssemblyVersionIsStampedAsMajorMinorZero()
    {
        // What set-version.yml stamps on an r3.5.2 build: AssemblyVersion 3.5.0.0, FileVersion/Informational 3.5.2.0.
        var assembly = BuildAssembly("3.5.0.0", "3.5.2.0", "3.5.2.0");

        Assert.Equal(new Version(3, 5, 2), CkEngineVersion.ReadRunningVersion(assembly));
    }

    [Fact]
    public void ReadRunningVersion_PrefersTheFileVersion_AndStripsSuffixesOfTheInformationalVersion()
    {
        Assert.Equal(new Version(3, 5, 2),
            CkEngineVersion.ReadRunningVersion(BuildAssembly("3.5.0.0", "3.5.2.0", "3.5.9.0-rc1+sha")));
        Assert.Equal(new Version(3, 5, 2),
            CkEngineVersion.ReadRunningVersion(BuildAssembly("3.5.0.0", null, "3.5.2.7-rc1+sha")));
    }

    [Fact]
    public void ReadRunningVersion_UnparsableVersions_FallBackToTheAssemblyVersionAndDoNotThrow()
    {
        Assert.Equal(new Version(3, 5, 0),
            CkEngineVersion.ReadRunningVersion(BuildAssembly("3.5.0.0", "garbage", "also garbage")));
        Assert.Equal(new Version(3, 5, 0), CkEngineVersion.ReadRunningVersion(BuildAssembly("3.5.0.0", null, null)));
        Assert.Equal(new Version(3, 5, 1),
            CkEngineVersion.ReadRunningVersion(BuildAssembly("3.5.0.0", "garbage", "3.5.1.0")));
    }

    [Theory]
    [InlineData("0.1.0.0", "0.1.2610.9010")] // main-line private feed build
    [InlineData("0.1.0.0", null)]
    public void ReadRunningVersion_MainLine_IsNullAndSkipsTheCheck(string assemblyVersion, string? fileVersion)
    {
        var assembly = BuildAssembly(assemblyVersion, fileVersion, fileVersion);

        Assert.Null(CkEngineVersion.ReadRunningVersion(assembly));
        Assert.True(CkEngineVersion.IsSatisfiedBy("1000.0.0", CkEngineVersion.ReadRunningVersion(assembly)));
    }

    [Fact]
    public void ReadRunningVersion_DebugL_999_AcceptsEveryModelButNotTheFuture()
    {
        var debugL = CkEngineVersion.ReadRunningVersion(BuildAssembly("999.0.0.0", "999.0.0.0", "999.0.0"));

        Assert.Equal(new Version(999, 0, 0), debugL);
        Assert.True(CkEngineVersion.IsSatisfiedBy("3.5.1", debugL));
        Assert.False(CkEngineVersion.IsSatisfiedBy("1000.0.0", debugL));
    }

    [Fact]
    public void OverrideCurrentForTests_PinsAndRestoresCurrent()
    {
        var ambient = CkEngineVersion.Current;
        using (CkEngineVersion.OverrideCurrentForTests(new Version(3, 5, 0, 7)))
        {
            Assert.Equal(new Version(3, 5, 0), CkEngineVersion.Current);
        }

        Assert.Equal(ambient, CkEngineVersion.Current);
    }

    private static Assembly BuildAssembly(string assemblyVersion, string? fileVersion, string? informationalVersion)
    {
        var builder = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("EngineVersionStub" + Guid.NewGuid().ToString("N")) { Version = Version.Parse(assemblyVersion) },
            AssemblyBuilderAccess.Run);
        if (fileVersion != null)
        {
            builder.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(AssemblyFileVersionAttribute).GetConstructor([typeof(string)])!, [fileVersion]));
        }

        if (informationalVersion != null)
        {
            builder.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!,
                [informationalVersion]));
        }

        return builder;
    }

    // ── replacesGenericCreate (AB#7024) ─────────────────────────────────────────────

    [Fact]
    public void RequiredMinEngineVersion_RaisedOnlyWhenAMethodSetsReplacesGenericCreate()
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var flagged = Model();
        Type(flagged, "Account").Methods!.Single(m => m.MethodId == "Lock-1").ReplacesGenericCreate = true;
        Assert.Equal(CkEngineVersion.ReplacesGenericCreateMinEngineVersion,
            CkEngineVersion.GetRequiredMinEngineVersion(flagged));
        Assert.True(Version.Parse(CkEngineVersion.ReplacesGenericCreateMinEngineVersion) >
                    Version.Parse(CkEngineVersion.CkV2MinEngineVersion));
    }

    [Fact]
    public void Code126_ModelWithReplacesGenericCreate_IsRefusedByAnEngineThatPredatesTheFlag()
    {
        // 3.5.33 is the last version without the field: it would drop the key silently, so it must refuse the model.
        var model = Model();
        Type(model, "Account").Methods!.Single(m => m.MethodId == "Lock-1").ReplacesGenericCreate = true;
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, new Version(3, 5, 33)));
        Assert.Equal(126, Assert.Single(operationResult.Messages).MessageNumber);

        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(),
            Version.Parse(CkEngineVersion.ReplacesGenericCreateMinEngineVersion)));
    }

    // ── caller keys: allowParentTenantAdministration / anyTenantCaller ─────────────

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RequiredMinEngineVersion_RaisedWhenAMethodSetsACallerKey(bool parent, bool anyCaller)
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var declared = Model();
        var authorization = Type(declared, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!;
        authorization.AllowParentTenantAdministration = parent;
        authorization.AnyTenantCaller = anyCaller;
        Assert.Equal(CkEngineVersion.MethodCallerKeysMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(declared));
        Assert.True(Version.Parse(CkEngineVersion.MethodCallerKeysMinEngineVersion) >
                    Version.Parse(CkEngineVersion.WriteAccessMinEngineVersion));

        // An interface method counts too.
        var onInterface = Model();
        (onInterface.Interfaces ??= []).Add(new CkInterfaceDto
        {
            InterfaceId = "Backups-1",
            Methods = [new() { MethodId = "Dump-1", Authorization = new() { Roles = ["Admin"], AllowParentTenantAdministration = parent, AnyTenantCaller = anyCaller } }]
        });
        Assert.Equal(CkEngineVersion.MethodCallerKeysMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(onInterface));
    }

    [Fact]
    public void Code126_ModelWithACallerKey_IsRefusedByAnEngineThatPredatesTheField()
    {
        var model = Model();
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!
            .AllowParentTenantAdministration = true;
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();
        var first = Version.Parse(CkEngineVersion.MethodCallerKeysMinEngineVersion);
        var predating = new Version(first.Major, first.Minor, first.Build - 1);

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, predating));
        Assert.Equal(126, Assert.Single(operationResult.Messages).MessageNumber);
        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(), first));
    }

    // ── authorization.dataAccess (AB#7036) ──────────────────────────────────────────

    [Fact]
    public void RequiredMinEngineVersion_RaisedOnlyWhenAMethodDeclaresDataAccess_AlsoWhenItIsWrite()
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var declared = Model();
        Type(declared, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!.DataAccess =
            CkMethodDataAccessDto.Read;
        Assert.Equal(CkEngineVersion.DataAccessMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(declared));
        Assert.True(Version.Parse(CkEngineVersion.DataAccessMinEngineVersion) >
                    Version.Parse(CkEngineVersion.CkV2MinEngineVersion));

        // An interface method counts, and the higher of two markers wins.
        var onInterface = Model();
        (onInterface.Interfaces ??= []).Add(new CkInterfaceDto
        {
            InterfaceId = "Readers-1",
            Methods = [new() { MethodId = "Peek-1", Authorization = new() { DataAccess = CkMethodDataAccessDto.Read } }]
        });
        Type(onInterface, "Account").Methods!.Single(m => m.MethodId == "Lock-1").ReplacesGenericCreate = true;
        var expected = new[] { CkEngineVersion.ReplacesGenericCreateMinEngineVersion, CkEngineVersion.DataAccessMinEngineVersion }
            .Select(Version.Parse).Max()!.ToString();
        Assert.Equal(expected, CkEngineVersion.GetRequiredMinEngineVersion(onInterface));
    }

    [Fact]
    public void Code126_ModelWithDataAccess_IsRefusedByAnEngineThatPredatesTheField()
    {
        // The last version without the field would drop the key and treat a Read method as Write.
        var model = Model();
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!.DataAccess =
            CkMethodDataAccessDto.Read;
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();
        var previous = Version.Parse(CkEngineVersion.DataAccessMinEngineVersion);
        var predating = new Version(previous.Major, previous.Minor, previous.Build - 1);

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, predating));
        Assert.Equal(126, Assert.Single(operationResult.Messages).MessageNumber);

        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(), previous));
    }

    // ── execution.mode (AB#6925) ────────────────────────────────────────────────────

    [Fact]
    public void RequiredMinEngineVersion_RaisedOnlyWhenAMethodSetsExecutionMode_AlsoWhenItIsSync()
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var asyncModel = Model();
        Type(asyncModel, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Execution =
            new CkMethodExecutionDto { TimeoutSeconds = 20, Mode = CkMethodModes.Async };
        Assert.Equal(CkEngineVersion.ExecutionModeMinEngineVersion,
            CkEngineVersion.GetRequiredMinEngineVersion(asyncModel));
        Assert.True(Version.Parse(CkEngineVersion.ExecutionModeMinEngineVersion) >
                    Version.Parse(CkEngineVersion.DataAccessMinEngineVersion));

        // An explicit 'sync' is still the key: an engine that predates it cannot tell the author meant it.
        var syncModel = Model();
        Type(syncModel, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Execution =
            new CkMethodExecutionDto { Mode = CkMethodModes.Sync };
        Assert.Equal(CkEngineVersion.ExecutionModeMinEngineVersion,
            CkEngineVersion.GetRequiredMinEngineVersion(syncModel));

        // Execution options without the key (timeout, idempotency) keep the model's other minimum.
        var withoutKey = Model();
        Type(withoutKey, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Execution =
            new CkMethodExecutionDto { TimeoutSeconds = 20, Idempotent = true };
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(withoutKey));

        // An interface method counts, and the higher of two markers wins.
        var onInterface = Model();
        (onInterface.Interfaces ??= []).Add(new CkInterfaceDto
        {
            InterfaceId = "Runners-1",
            Methods = [new() { MethodId = "Run-1", Execution = new() { TimeoutSeconds = 20, Mode = CkMethodModes.Async } }]
        });
        Type(onInterface, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Authorization!.DataAccess =
            CkMethodDataAccessDto.Read;
        var expected = new[] { CkEngineVersion.DataAccessMinEngineVersion, CkEngineVersion.ExecutionModeMinEngineVersion }
            .Select(Version.Parse).Max()!.ToString();
        Assert.Equal(expected, CkEngineVersion.GetRequiredMinEngineVersion(onInterface));
    }

    [Fact]
    public void Code126_ModelWithExecutionMode_IsRefusedByAnEngineThatPredatesTheField()
    {
        // The last version without the field would drop the key and run an async method as sync.
        var model = Model();
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Execution =
            new CkMethodExecutionDto { TimeoutSeconds = 20, Mode = CkMethodModes.Async };
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();
        var previous = Version.Parse(CkEngineVersion.ExecutionModeMinEngineVersion);
        var predating = new Version(previous.Major, previous.Minor, previous.Build - 1);

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, predating));
        Assert.Equal(126, Assert.Single(operationResult.Messages).MessageNumber);

        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(), previous));
    }

    // ── writeAccess (AB#8574) ───────────────────────────────────────────────────────

    [Fact]
    public void RequiredMinEngineVersion_RaisedOnlyWhenATypeDeclaresWriteAccess()
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var restricted = Model();
        Type(restricted, "Principal").WriteAccess = new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] };
        Assert.Equal(CkEngineVersion.WriteAccessMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(restricted));
        Assert.True(Version.Parse(CkEngineVersion.WriteAccessMinEngineVersion) >
                    Version.Parse(CkEngineVersion.ExecutionModeMinEngineVersion));

        // The higher of two markers wins.
        var both = Model();
        Type(both, "Principal").WriteAccess = new CkTypeWriteAccessDto { Channels = ["System.Ai/Tools"] };
        Type(both, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Execution =
            new CkMethodExecutionDto { Mode = CkMethodModes.Async };
        Assert.Equal(CkEngineVersion.WriteAccessMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(both));
    }

    [Fact]
    public void Code126_ModelWithWriteAccess_IsRefusedByAnEngineThatPredatesTheField()
    {
        // The last version without the field would drop the key and let every caller write the type.
        var model = Model();
        Type(model, "Principal").WriteAccess = new CkTypeWriteAccessDto { Principals = [CkWritePrincipals.Interactive] };
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();
        var first = Version.Parse(CkEngineVersion.WriteAccessMinEngineVersion);
        var predating = new Version(first.Major, first.Minor, first.Build - 1);

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, predating));
        var message = Assert.Single(operationResult.Messages);
        Assert.Equal(126, message.MessageNumber);
        Assert.Contains(CkEngineVersion.WriteAccessMinEngineVersion, message.MessageText);

        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(), first));
    }

    // ── sensitive method result (AB#7006) ───────────────────────────────────────────

    [Fact]
    public void RequiredMinEngineVersion_RaisedOnlyWhenAMethodResultIsSensitive()
    {
        var plain = Model();
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(plain));

        var marked = Model();
        Type(marked, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Result!.Sensitive = true;
        Assert.Equal(CkEngineVersion.SensitiveResultMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(marked));
        Assert.True(Version.Parse(CkEngineVersion.SensitiveResultMinEngineVersion) >
                    Version.Parse(CkEngineVersion.CkV2MinEngineVersion));
    }

    [Fact]
    public void RequiredMinEngineVersion_AnInterfaceMethodWithASensitiveResultRaisesIt_TheHigherOfTwoMarkersWins()
    {
        var model = Model();
        (model.Interfaces ??= []).Add(new CkInterfaceDto
        {
            InterfaceId = "Tokens-1",
            Methods = [new() { MethodId = "IssueToken-1", Result = new() { ValueType = AttributeValueTypesDto.String, Sensitive = true } }]
        });
        Assert.Equal(CkEngineVersion.SensitiveResultMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(model));

        // With replacesGenericCreate as well, the higher of the two constants is written.
        Type(model, "Account").Methods!.Single(m => m.MethodId == "Lock-1").ReplacesGenericCreate = true;
        var expected = new[] { CkEngineVersion.ReplacesGenericCreateMinEngineVersion, CkEngineVersion.SensitiveResultMinEngineVersion }
            .Select(Version.Parse).Max()!.ToString();
        Assert.Equal(expected, CkEngineVersion.GetRequiredMinEngineVersion(model));
    }

    [Fact]
    public void Code126_ModelWithASensitiveResult_IsRefusedByAnEngineThatPredatesTheMarker_ButAModelWithoutItStillReads()
    {
        // 3.5.35 is the last version without the field: it would drop the key silently (and redact nothing).
        var model = Model();
        Type(model, "Principal").Methods!.Single(m => m.MethodId == "ChangePassword-1").Result!.Sensitive = true;
        model.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(model);
        var operationResult = new OperationResult();

        Assert.False(CkEngineVersion.CheckModel(model, "loc", operationResult, new Version(3, 5, 35)));
        Assert.Equal(126, Assert.Single(operationResult.Messages).MessageNumber);
        Assert.True(CkEngineVersion.CheckModel(model, "loc", new OperationResult(),
            Version.Parse(CkEngineVersion.SensitiveResultMinEngineVersion)));

        // A model that does not use the marker keeps the CK v2 floor and still reads at 3.5.1.
        var plain = Model();
        plain.MinEngineVersion = CkEngineVersion.GetRequiredMinEngineVersion(plain);
        Assert.Equal(CkEngineVersion.CkV2MinEngineVersion, plain.MinEngineVersion);
        Assert.True(CkEngineVersion.CheckModel(plain, "loc", new OperationResult(), new Version(3, 5, 1)));
    }
}
