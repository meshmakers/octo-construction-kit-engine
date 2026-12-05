using System.Text.RegularExpressions;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.SemVer;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.SemVer;
using Meshmakers.Octo.ConstructionKit.Engine.Versioning;
using Microsoft.Extensions.DependencyInjection;

namespace Meshmakers.Octo.ConstructionKit.Compiler.Tests;

/// <summary>
///     AB#8597 (Feature AB#5697 F4.3, Epic AB#5584): the real System.StreamData sources (<c>src/StreamDataCkModel</c>) are
///     <c>ckLanguage: 2</c> from 1.23.0 on and a MINOR against the ckLanguage 1 release 1.22.0. Raising the language flips
///     the <c>derivable</c> default from <c>Any</c> to <c>Model</c> (SemVer row T6); the model therefore declares
///     <c>derivable: Any</c> on every type and record. The ckLanguage 1 baseline is derived from the same sources (language key
///     and explicit modifiers removed), so the test needs no stored copy of 1.22.0.
/// </summary>
public sealed class StreamDataCkLanguage2Tests : IDisposable
{
    private const string BaselineVersion = "1.22.0";

    private static readonly string[] ExpectedTypes = ["Archive", "RawArchive", "RecomputeJob", "RollupArchive", "TimeRangeArchive"];

    /// <summary>The records of 1.22.0: each declares <c>derivable: Any</c>.</summary>
    private static readonly string[] PreExistingRecords =
    [
        "CkArchiveColumn", "CkArchiveConflictKey", "CkArchiveDirtyWindow", "CkArchiveRecomputeRange", "CkRollupAggregation",
        "CkRollupSourceReference"
    ];

    /// <summary>
    ///     The parameter and result records of the archive lifecycle methods (AB#8598, 1.24.0). New records keep the ckLanguage 2
    ///     default <c>derivable: Model</c>: they are method inputs and answers, not extension points.
    /// </summary>
    internal static readonly string[] MethodRecords =
        ["ArchiveColumnSpec", "ArchiveRedactionResult", "ArchiveTransitionResult", "RecomputeJobInfo", "RollupArchiveCreateInput",
            "TimeRangeArchiveCreateInput"];

    /// <summary>The files that hold only the method records and their attributes (AB#8598).</summary>
    internal static readonly string[] MethodOnlyFiles = ["records/archiveMethodRecords.yaml", "attributes/archiveMethodAttributes.yaml"];

    private readonly InMemoryPublishedCatalog _published = new();
    private readonly CkCompileFixture _fixture;
    private int _outputCounter;

    public StreamDataCkLanguage2Tests()
    {
        _fixture = new CkCompileFixture(s => s.AddSingleton<ICatalog>(_published));
    }

    public void Dispose() => _fixture.Dispose();

    private static string RealSource(string project)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "src", project, "ConstructionKit");
            if (File.Exists(Path.Combine(candidate, "ckModel.yaml")))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException($"src/{project}/ConstructionKit not found above " + AppContext.BaseDirectory);
    }

    private static string RealStreamDataSource() => RealSource("StreamDataCkModel");

    /// <summary>Copies the real System.StreamData sources; <paramref name="transform" /> may rewrite any YAML file (relative path, text).</summary>
    private string CopyStreamData(string name, Func<string, string, string> transform)
    {
        var source = RealStreamDataSource();
        var target = Path.Combine(_fixture.Root, "src", name, "ConstructionKit");
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(source, file);
            var destination = Path.Combine(target, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (relative.EndsWith(".yaml", StringComparison.Ordinal))
            {
                File.WriteAllText(destination, transform(relative.Replace('\\', '/'), File.ReadAllText(file)));
            }
            else
            {
                File.Copy(file, destination);
            }
        }

        return target;
    }

    private static string SetVersion(string yaml, string version) =>
        Regex.Replace(yaml, @"modelId: ""?System\.StreamData-[\d.]+""?", $"modelId: System.StreamData-{version}");

    private static string RemoveLine(string yaml, string line) =>
        string.Join("\n", yaml.Split('\n').Where(l => l.Trim() != line));

    /// <summary>
    ///     Removes every <c>methods:</c> block (the block ends at the next line that is not deeper indented). Methods need
    ///     <c>ckLanguage: 2</c>, so a ckLanguage 1 copy of the sources must not carry them (AB#8598).
    /// </summary>
    internal static string RemoveMethods(string yaml)
    {
        var result = new List<string>();
        int? blockIndent = null;
        foreach (var line in yaml.Split('\n'))
        {
            var indent = line.Length - line.TrimStart().Length;
            if (blockIndent is { } open)
            {
                if (line.Trim().Length == 0 || indent > open)
                {
                    continue;
                }

                blockIndent = null;
            }

            if (line.Trim() == "methods:")
            {
                blockIndent = indent;
                continue;
            }

            result.Add(line);
        }

        return string.Join("\n", result);
    }

    /// <summary>
    ///     The ckLanguage 1 System.StreamData: same sources without the language key, the explicit modifiers and the CK methods
    ///     with their records (methods exist only in ckLanguage 2).
    /// </summary>
    private string CopyV1StreamData(string version) =>
        CopyStreamData($"streamdata-v1-{version}", (path, yaml) => path == "ckModel.yaml"
            ? RemoveLine(SetVersion(yaml, version), "ckLanguage: 2")
            : MethodOnlyFiles.Contains(path)
                ? RemoveElementsOf(yaml)
                : RemoveMethods(RemoveLine(yaml, "derivable: Any")));

    /// <summary>Keeps only the schema line of a method-only file, so the copy holds none of its elements.</summary>
    internal static string RemoveElementsOf(string yaml) =>
        yaml.Split('\n')[0] + (yaml.Contains("\nrecords:", StringComparison.Ordinal) ? "\nrecords: []\n" : "\nattributes: []\n");

    /// <summary>System.StreamData depends on System; the real System goes into the fixture's local catalog first.</summary>
    private async Task PublishSystemAsync()
    {
        var system = RealSource("SystemCkModel");
        var compiled = await _fixture.CompileAsync(system);
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(LocalFileSystemCatalog.Name, compiled,
            new OriginFileResolver(system), isForced: true);
    }

    private async Task<CkCompiledModelRoot> CompileStreamDataAsync(string sourceDir)
    {
        await PublishSystemAsync();
        return await _fixture.CompileAsync(sourceDir);
    }

    private async Task PublishBaselineAsync()
    {
        var baseline = CopyV1StreamData(BaselineVersion);
        var compiled = await CompileStreamDataAsync(baseline);
        Assert.True(compiled.EffectiveCkLanguage < 2);
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);
    }

    private async Task<CkCompileGateResult> RunGateAsync(string sourceDir)
    {
        var operationResult = new OperationResult();
        var output = Path.Combine(_fixture.Root, "out", $"run{_outputCounter++}");
        var compileResult = await _fixture.Services.GetRequiredService<ICompilerService>()
            .CompileAsync(sourceDir, output, null, operationResult);
        Assert.False(operationResult.HasErrors, string.Join(Environment.NewLine, operationResult.Messages));
        await using var stream = File.OpenRead(compileResult.CompiledModelFile);
        var compiled = await _fixture.Services.GetRequiredService<ICkSerializer>()
            .DeserializeCompiledModelRootAsync(stream, compileResult.CompiledModelFile, operationResult);
        return await _fixture.Services.GetRequiredService<CkCompileGate>().RunAsync(compiled, CkBaselineSource.Remote);
    }

    private static string[] Errors(CkCompileGateResult result) =>
        result.Messages.Where(m => m.Severity == CkCompileGateSeverity.Error).Select(m => m.Code ?? "").ToArray();

    [Fact]
    public async Task StreamData_Is_1_30_0_OnCkLanguage2_WithMinEngineVersion3567_AndPublishedToTheV3RootOnly()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());

        Assert.Equal("System.StreamData", compiled.ModelId.Name);
        // 1.23.0 (AB#8597) raised the language; 1.24.0 (AB#8598) adds the archive lifecycle methods, 1.25.0 (AB#8599) the
        // rollup control methods, 1.26.0 (AB#9016) the rtId sets of the late-delivery recompute, 1.27.0 (AB#6247) the status
        // reason, the Hidden columns of a Failed archive and RedactHiddenColumns, 1.28.0 (AB#8600) the column methods, 1.29.0
        // RedactHiddenColumns-2 with the confirmed columns, 1.30.0 (AB#9056) the asynchronous Recompute-2 and
        // BackfillFromSource-2.
        Assert.Equal(new Version(1, 30, 0), new Version(compiled.ModelId.Version.ToString()));
        Assert.Equal(2, compiled.EffectiveCkLanguage);
        // Pinned exactly: a higher value means every service below it can no longer import System.StreamData. A feature that
        // raises it is a deliberate rollout decision and updates this assertion. 1.30.0 (AB#9056) raised it from 3.5.1 to the
        // engine that reads execution.mode (released 2026-11-07), for the asynchronous Recompute-2 and BackfillFromSource-2.
        Assert.Equal(CkEngineVersion.ExecutionModeMinEngineVersion, CkEngineVersion.GetRequiredMinEngineVersion(compiled));
        Assert.Equal("3.5.67", CkEngineVersion.GetRequiredMinEngineVersion(compiled));
        // The compiled value also carries the minimum of the dependencies: System 2.11.0 declares writeAccess blocks on
        // its registry types and needs the writeAccess engine, which is higher than the model's own minimum.
        Assert.Equal(CkEngineVersion.WriteAccessMinEngineVersion, compiled.MinEngineVersion);
        Assert.True(CkCatalogLayout.RequiresV3(compiled));
        Assert.Equal(CkCatalogLayout.V3Root, CkCatalogLayout.GetPublishRoot(compiled));
    }

    [Fact]
    public async Task EveryType_AndRecord_DeclaresDerivableAny_AndStaysPublic()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());

        Assert.Equal(ExpectedTypes, compiled.Types!.Select(t => t.TypeId.Name).Order());
        Assert.Equal(PreExistingRecords.Concat(MethodRecords).Order(StringComparer.Ordinal),
            compiled.Records!.Select(r => r.RecordId.Name).Order(StringComparer.Ordinal));
        Assert.All(compiled.Types!, t => Assert.True(t.Derivable == CkDerivableDto.Any, $"{t.TypeId.Name}: {t.Derivable}"));
        Assert.All(compiled.Records!.Where(r => PreExistingRecords.Contains(r.RecordId.Name)),
            r => Assert.True(r.Derivable == CkDerivableDto.Any, $"{r.RecordId.Name}: {r.Derivable}"));
        Assert.All(compiled.Records!.Where(r => MethodRecords.Contains(r.RecordId.Name)),
            r => Assert.Equal(CkDerivableDto.Model, CkModifiers.ResolveDerivable(r.Derivable, 2)));
        Assert.All(compiled.Types!, t => Assert.Equal(CkVisibilityDto.Public, CkModifiers.ResolveVisibility(t.Visibility)));
        Assert.All(compiled.Records!, r => Assert.Equal(CkVisibilityDto.Public, CkModifiers.ResolveVisibility(r.Visibility)));
    }

    /// <summary>
    ///     No attribute is tightened and no interface is implemented in 1.23.0. Tightening an attribute that is not
    ///     <c>securitySensitive</c> is a MAJOR (row T7; the first-release exception T7a needs the marker), and no System.StreamData
    ///     attribute is a credential. No type carries <c>System/Name</c>, <c>System/Description</c>, <c>System/Enabled</c> or
    ///     <c>System/ParentChild</c>, so none can implement <c>Named-1</c>, <c>Describable-1</c>, <c>Enableable-1</c> or
    ///     <c>Hierarchical-1</c>. Changing either later is a deliberate, versioned decision that must update this test.
    /// </summary>
    [Fact]
    public async Task NoAttribute_IsTightenedOrSensitive_AndNoTypeImplementsAnInterface()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());

        var tightened = (compiled.Types ?? [])
            .SelectMany(t => (t.Attributes ?? []).Select(a => (Owner: t.TypeId.Name, Attribute: a)))
            .Concat((compiled.Records ?? []).SelectMany(r => (r.Attributes ?? []).Select(a => (Owner: r.RecordId.Name, Attribute: a))))
            .Where(x => x.Attribute.Access is not null && x.Attribute.Access != CkAttributeAccessDto.ReadWrite)
            .Select(x => $"{x.Owner}.{x.Attribute.AttributeName}")
            .ToList();
        Assert.Empty(tightened);
        Assert.DoesNotContain(compiled.Attributes ?? [], a => a.SecuritySensitive == true);
        Assert.All(compiled.Types!, t => Assert.True(t.Implements is null || t.Implements.Count == 0, t.TypeId.Name));
    }

    [Fact]
    public async Task StreamData_AgainstTheCkLanguage1Release_1_22_0_IsAMinor_NotAMajor()
    {
        await PublishBaselineAsync();

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict!.RequiredLevel);
        Assert.Contains(BaselineVersion, result.Verdict.BaselineId.ToString());
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.Level == CkSemVerLevel.Major);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }

    [Fact]
    public async Task WithoutTheExplicitDerivableAny_TheSameSwitchWouldBeAMajor()
    {
        // Negative control: ckLanguage 2 alone flips every derivable default to Model.
        await PublishBaselineAsync();
        var trap = CopyStreamData("streamdata-trap", (path, yaml) => path == "ckModel.yaml" ? yaml : RemoveLine(yaml, "derivable: Any"));

        var result = await RunGateAsync(trap);

        Assert.Contains("OCTO-CK200", Errors(result));
        Assert.Contains(result.Verdict!.ClassifiedChanges,
            c => c.Level == CkSemVerLevel.Major && c.Change.Property == "derivable");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    public async Task AModelOfAnotherRepository_DerivesFromArchive_AndTheRecords_WithoutMessage113(int? dependentLanguage)
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(LocalFileSystemCatalog.Name, compiled,
            new OriginFileResolver(RealStreamDataSource()), isForced: true);

        var result = new OperationResult();
        var dependent = _fixture.WriteSource($"dep-{dependentLanguage}", "Dependent-1.0.0",
            ["System-[2.5,3.0)", "System.StreamData-[1.23,2.0)"],
            new Dictionary<string, string>
            {
                ["types/t.yaml"] =
                    "types:\n  - typeId: MyArchive\n    derivedFromCkTypeId: ${System.StreamData}/Archive\n    isAbstract: true\n",
                ["records/r.yaml"] =
                    "records:\n  - recordId: MyColumn\n    derivedFromCkRecordId: ${System.StreamData}/CkArchiveColumn\n"
            }, dependentLanguage);

        await _fixture.Services.GetRequiredService<ICompilerService>().CompileInMemoryAsync(dependent, result);

        Assert.DoesNotContain(result.Messages, m => m.MessageNumber == 113);
        Assert.False(result.HasErrors, string.Join(Environment.NewLine, result.Messages));
    }

    // ---------- AB#8598 (1.24.0): archive lifecycle methods -------------------------------------------------------------

    /// <summary>The error codes of the streamData mutations (asset repository) plus STREAMDATA_NOT_ENABLED, on every method.</summary>
    private static readonly string[] ArchiveMethodErrorCodes =
    [
        "STREAMDATA_ACTIVATION_FAILED", "STREAMDATA_ARCHIVE_NOT_ACTIVATED", "STREAMDATA_ARCHIVE_NOT_FOUND", "STREAMDATA_ERROR",
        "STREAMDATA_INVALID_TRANSITION", "STREAMDATA_NOT_ENABLED", "STREAMDATA_PATH_INVALID", "STREAMDATA_SCHEMA_IMMUTABLE"
    ];

    /// <summary>
    ///     AB#8598: the seven streamData mutations have a CK method each. The lifecycle methods sit on the abstract
    ///     <c>Archive</c> (every concrete archive inherits them), the create methods are static on the two archive types that have
    ///     a create mutation. Role StreamDataAdmin (the role the mutations check), every STREAMDATA_* code of the mutations, an
    ///     explicit timeout, and no replacesGenericCreate (blueprints seed archives through ImportRt).
    /// </summary>
    [Fact]
    public async Task ArchiveLifecycleMethods_CarryTheContractOfTheMutations()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var types = compiled.Types!.ToDictionary(t => t.TypeId.Name);

        var archive = types["Archive"].Methods!.ToDictionary(m => m.MethodId);
        Assert.Equal(["Activate-1", "DeleteArchive-1", "Disable-1", "Enable-1", "RedactHiddenColumns-1", "RedactHiddenColumns-2",
                "RetryActivation-1"],
            archive.Keys.Except(ColumnMethodIds).Order(StringComparer.Ordinal));
        // AB#6247: RedactHiddenColumns replaces no mutation; its contract is pinned in RedactHiddenColumns_*. The column methods
        // of 1.28.0 (AB#8600) are pinned in ColumnMethods_*.
        archive.Remove("RedactHiddenColumns-1");
        archive.Remove("RedactHiddenColumns-2");
        foreach (var id in ColumnMethodIds)
        {
            archive.Remove(id);
        }
        foreach (var id in new[] { "Activate-1", "Disable-1", "Enable-1", "RetryActivation-1" })
        {
            Assert.Equal(CkMethodKindDto.Instance, archive[id].Kind);
            Assert.Empty(archive[id].Parameters ?? []);
            Assert.Equal(AttributeValueTypesDto.Record, archive[id].Result!.ValueType);
            Assert.Equal("ArchiveTransitionResult", archive[id].Result!.ValueCkRecordId!.ElementId.Name);
        }

        Assert.Equal(AttributeValueTypesDto.Boolean, archive["DeleteArchive-1"].Result!.ValueType);
        Assert.True(archive["Activate-1"].Execution!.Idempotent, "activateArchive is idempotent on Activated");

        var creates = new[] { ("TimeRangeArchive", "TimeRangeArchiveCreateInput"), ("RollupArchive", "RollupArchiveCreateInput") };
        foreach (var (type, input) in creates)
        {
            var create = Assert.Single(types[type].Methods!, m => m.Kind == CkMethodKindDto.Static);
            Assert.Equal("CreateArchive-1", create.MethodId);
            Assert.Equal(CkMethodKindDto.Static, create.Kind);
            var parameter = Assert.Single(create.Parameters!);
            Assert.Equal(("archive", AttributeValueTypesDto.Record, input),
                (parameter.Name, parameter.ValueType, parameter.ValueCkRecordId!.ElementId.Name));
            Assert.Equal(AttributeValueTypesDto.String, create.Result!.ValueType);
        }

        Assert.Null(types["RawArchive"].Methods);
        Assert.Null(types["RecomputeJob"].Methods);

        // Recompute-2 and BackfillFromSource-2 (1.30.0, AB#9056) are asynchronous and add STREAMDATA_RECOMPUTE_FAILED; their
        // contract is pinned in RecomputeAndBackfill2_AreAsync_AndDeprecateTheSyncVersions
        var all = archive.Values.Concat(types["TimeRangeArchive"].Methods!)
            .Concat(types["RollupArchive"].Methods!.Where(m => m.MethodId is not ("Recompute-2" or "BackfillFromSource-2")))
            .ToList();
        Assert.Equal(12, all.Count);
        Assert.All(all, m =>
        {
            Assert.Equal(["StreamDataAdmin"], m.Authorization!.Roles!);
            Assert.Equal(ArchiveMethodErrorCodes, m.Errors!.Select(e => e.Code).Order(StringComparer.Ordinal));
            Assert.True(m.Execution!.TimeoutSeconds is > 0, m.MethodId);
            Assert.Null(m.Execution.Mode);
            Assert.False(m.ReplacesGenericCreate, m.MethodId);
            Assert.DoesNotContain(m.Parameters ?? [], p => p.Sensitive);
        });
    }

    /// <summary>
    ///     AB#8599: rollup control and recomputation as instance methods of RollupArchive, with the arguments and answers of
    ///     freezeRollupArchive, unfreezeRollupArchive, rewindRollupWatermark, recomputeArchive and backfillRollupFromSource.
    /// </summary>
    [Fact]
    public async Task RollupControlMethods_CarryTheContractOfTheMutations()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var rollup = compiled.Types!.Single(t => t.TypeId.Name == "RollupArchive").Methods!.ToDictionary(m => m.MethodId);

        // Recompute-2 and BackfillFromSource-2: AB#9056 (1.30.0), see RecomputeAndBackfill2_AreAsync_AndDeprecateTheSyncVersions
        Assert.Equal(["BackfillFromSource-1", "BackfillFromSource-2", "CreateArchive-1", "Freeze-1", "Recompute-1", "Recompute-2",
                "RewindWatermark-1", "Unfreeze-1"],
            rollup.Keys.Order(StringComparer.Ordinal));
        Assert.All(rollup.Values.Where(m => m.MethodId != "CreateArchive-1"),
            m => Assert.Equal(CkMethodKindDto.Instance, m.Kind));

        static (string, AttributeValueTypesDto, bool)[] Parameters(CkMethodDto m) =>
            (m.Parameters ?? []).Select(p => (p.Name, p.ValueType, p.IsOptional)).ToArray();

        Assert.Equal([("until", AttributeValueTypesDto.DateTime, false)], Parameters(rollup["Freeze-1"]));
        Assert.Equal([("acceptGaps", AttributeValueTypesDto.Boolean, true)], Parameters(rollup["Unfreeze-1"]));
        Assert.Equal([("toBucketEnd", AttributeValueTypesDto.DateTime, false)], Parameters(rollup["RewindWatermark-1"]));
        Assert.Equal(
            [("from", AttributeValueTypesDto.DateTime, false), ("to", AttributeValueTypesDto.DateTime, false),
             ("rtIdScope", AttributeValueTypesDto.String, true)],
            Parameters(rollup["Recompute-1"]));
        Assert.Empty(Parameters(rollup["BackfillFromSource-1"]));

        foreach (var id in new[] { "Freeze-1", "Unfreeze-1", "RewindWatermark-1" })
        {
            Assert.Equal("ArchiveTransitionResult", rollup[id].Result!.ValueCkRecordId!.ElementId.Name);
        }

        foreach (var id in new[] { "Recompute-1", "BackfillFromSource-1" })
        {
            Assert.Equal("RecomputeJobInfo", rollup[id].Result!.ValueCkRecordId!.ElementId.Name);
            Assert.False(rollup[id].Execution!.Idempotent, id);
            Assert.Null(rollup[id].Execution!.Mode); // synchronous, as the mutations; the async versions are -2 (1.30.0)
        }

        var jobInfo = compiled.Records!.Single(r => r.RecordId.Name == "RecomputeJobInfo");
        // ComputedColumnName: AB#8600 (1.28.0), set for the jobs of the computed column methods
        Assert.Equal(["ComputedColumnName", "DurationMs", "ErrorReason", "FinishedAt", "JobRtId", "LastProgressAt", "RowsProcessed",
                "StartedAt", "State", "WindowsProcessed"],
            jobInfo.Attributes!.Select(a => a.AttributeName).Order(StringComparer.Ordinal));
    }

    /// <summary>
    ///     AB#8599: 1.25.0 against 1.24.0 (the same sources without the rollup control methods, RecomputeJobInfo and its
    ///     attributes) is a Minor without acknowledgement.
    /// </summary>
    [Fact]
    public async Task StreamData_1_25_0_AgainstThe_1_24_0_Release_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.24.0", (path, yaml) => path switch
        {
            "ckModel.yaml" => SetVersion(yaml, "1.24.0"),
            "types/archive.yaml" => WithoutStreamData_1_27_0(path, yaml),
            "attributes/archiveAttributes.yaml" => WithoutStreamData_1_27_0(path, yaml),
            "types/rollupArchive.yaml" => CutFrom(yaml, "      # AB#8599 (1.25.0)"),
            "records/archiveMethodRecords.yaml" => CutFrom(yaml, "  # AB#8599 (System.StreamData 1.25.0)"),
            "attributes/archiveMethodAttributes.yaml" => CutFrom(yaml, "  # ---------- RecomputeJobInfo (AB#8599"),
            _ => yaml
        });
        var compiled = await CompileStreamDataAsync(baseline);
        Assert.Single(compiled.Types!.Single(t => t.TypeId.Name == "RollupArchive").Methods!);
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.24.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }

    /// <summary>
    ///     The sources of 1.26.0: the current ones without the AB#6247 additions (Archive.StatusReason, Archive.HiddenColumns,
    ///     RedactHiddenColumns-1, ArchiveRedactionResult, ArchiveMethod.RemovedColumns).
    /// </summary>
    private static string WithoutStreamData_1_27_0(string path, string yaml) => path switch
    {
        "types/archive.yaml" => CutFrom(RemoveBlock(yaml, "      # ---------- Status reason and Hidden columns (AB#6247",
            "    # AB#8598 (1.24.0"), "      # AB#6247 (1.27.0)"),
        "attributes/archiveAttributes.yaml" => CutFrom(yaml, "  # ---------- AB#6247 (1.27.0)"),
        "records/archiveMethodRecords.yaml" => CutFrom(WithoutStreamData_1_28_0(path, yaml), "  # AB#6247 (1.27.0)"),
        "attributes/archiveMethodAttributes.yaml" => CutFrom(yaml, "  # ---------- ArchiveRedactionResult (AB#6247"),
        _ => yaml
    };

    /// <summary>
    ///     The sources of 1.27.0: the current ones without the AB#8600 additions (the six column methods on Archive,
    ///     RecomputeJobInfo.ComputedColumnName and its attribute).
    /// </summary>
    private static string WithoutStreamData_1_28_0(string path, string yaml) => path switch
    {
        "types/archive.yaml" => CutFrom(WithoutStreamData_1_29_0(path, yaml), "      # AB#8600 (1.28.0"),
        "records/archiveMethodRecords.yaml" => RemoveBlock(yaml, "      # AB#8600 (1.28.0)", "  # AB#6247 (1.27.0)"),
        "attributes/archiveMethodAttributes.yaml" => CutFrom(yaml, "  # ---------- Computed column jobs (AB#8600"),
        // the published 1.27.0 has neither the -2 rollup methods nor their deprecation notes (1.30.0)
        "types/rollupArchive.yaml" => WithoutStreamData_1_30_0(path, yaml),
        _ => yaml
    };

    /// <summary>
    ///     The sources of 1.28.0: the current ones without RedactHiddenColumns-2 and with the description of
    ///     RedactHiddenColumns-1 as published in 1.28.0 (without the deprecation note).
    /// </summary>
    private static string WithoutStreamData_1_29_0(string path, string yaml)
    {
        yaml = WithoutStreamData_1_30_0(path, yaml);
        if (path != "types/archive.yaml")
        {
            return yaml;
        }

        const string deprecation = " DEPRECATED (1.29.0): drops whatever is Hidden at execution time, also columns that became " +
                                   "Hidden after the caller read the archive; call RedactHiddenColumns-2, which drops only the " +
                                   "columns the caller confirmed. Removed in the next major of System.StreamData.";
        Assert.Contains(deprecation, yaml, StringComparison.Ordinal);
        return RemoveBlock(yaml.Replace(deprecation, string.Empty, StringComparison.Ordinal),
            "      # 1.29.0: the redaction with the columns the caller confirmed", "      # AB#8600 (1.28.0");
    }

    /// <summary>
    ///     The sources of 1.29.0: the current ones without Recompute-2 and BackfillFromSource-2 and with the descriptions of
    ///     Recompute-1 and BackfillFromSource-1 as published in 1.29.0 (without the deprecation notes).
    /// </summary>
    private static string WithoutStreamData_1_30_0(string path, string yaml)
    {
        if (path != "types/rollupArchive.yaml")
        {
            return yaml;
        }

        foreach (var deprecation in StreamData_1_30_0_Deprecations)
        {
            Assert.Contains(deprecation, yaml, StringComparison.Ordinal);
            yaml = yaml.Replace(deprecation, string.Empty, StringComparison.Ordinal);
        }

        return CutFrom(yaml, "      # AB#9056 (1.30.0");
    }

    /// <summary>The deprecation notes 1.30.0 appended to the descriptions of Recompute-1 and BackfillFromSource-1.</summary>
    private static readonly string[] StreamData_1_30_0_Deprecations =
    [
        " DEPRECATED (1.30.0): the call blocks until the recompute ended; call Recompute-2, which returns an operation handle " +
        "at once that runtime.operations follows. Removed in the next major of System.StreamData.",
        " DEPRECATED (1.30.0): the answer is the Pending job only; call BackfillFromSource-2, which returns an operation handle " +
        "that runtime.operations follows until the backfill ended. Removed in the next major of System.StreamData."
    ];

    /// <summary>The YAML without the lines from <paramref name="startMarker" /> up to (not including) <paramref name="endMarker" />.</summary>
    private static string RemoveBlock(string yaml, string startMarker, string endMarker)
    {
        var start = yaml.IndexOf("\n" + startMarker, StringComparison.Ordinal);
        var end = yaml.IndexOf("\n" + endMarker, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"block '{startMarker}' .. '{endMarker}' not found");
        return yaml[..start] + yaml[end..];
    }

    /// <summary>
    ///     AB#6247: 1.27.0 against 1.26.0 (the same sources without the status reason, the Hidden columns and the redaction
    ///     method) is a Minor without acknowledgement.
    /// </summary>
    [Fact]
    public async Task StreamData_1_27_0_AgainstThe_1_26_0_Release_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.26.0", (path, yaml) =>
            path == "ckModel.yaml" ? SetVersion(yaml, "1.26.0") : WithoutStreamData_1_27_0(path, yaml));
        var compiled = await CompileStreamDataAsync(baseline);
        Assert.DoesNotContain(compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!,
            m => m.MethodId == "RedactHiddenColumns-1");
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.26.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }

    /// <summary>
    ///     AB#6247: the redaction is destructive, so it needs the explicit confirmation parameter and the admin role, and the
    ///     status reason and Hidden columns are runtime state written by the platform.
    /// </summary>
    [Fact]
    public async Task RedactHiddenColumns_IsAnAdminMethod_WithAnExplicitDataLossConfirmation()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var archive = compiled.Types!.Single(t => t.TypeId.Name == "Archive");
        var redact = archive.Methods!.Single(m => m.MethodId == "RedactHiddenColumns-1");

        Assert.Equal(CkMethodKindDto.Instance, redact.Kind);
        var confirm = Assert.Single(redact.Parameters!);
        Assert.Equal(("confirmDataLoss", AttributeValueTypesDto.Boolean, false),
            (confirm.Name, confirm.ValueType, confirm.IsOptional));
        Assert.Equal("ArchiveRedactionResult", redact.Result!.ValueCkRecordId!.ElementId.Name);
        Assert.Equal(["StreamDataAdmin"], redact.Authorization!.Roles!);
        Assert.Contains("DESTRUCTIVE", redact.Description, StringComparison.Ordinal);
        Assert.Contains("STREAMDATA_CONFIRMATION_REQUIRED", redact.Errors!.Select(e => e.Code));
        Assert.Contains("STREAMDATA_REDACTION_BLOCKED", redact.Errors!.Select(e => e.Code));
        Assert.Null(redact.Execution!.Mode);

        var result = compiled.Records!.Single(r => r.RecordId.Name == "ArchiveRedactionResult");
        Assert.Equal(["ArchiveRtId", "RemovedColumns", "Status"],
            result.Attributes!.Select(a => a.AttributeName).Order(StringComparer.Ordinal));
        foreach (var name in new[] { "StatusReason", "HiddenColumns" })
        {
            var assignment = archive.Attributes!.Single(a => a.AttributeName == name);
            Assert.True(assignment.IsOptional, name);
            var definition = compiled.Attributes!.Single(a => a.AttributeId.Name == $"Archive.{name}");
            Assert.True(definition.IsRuntimeState, name);
        }
    }

    // ---------- AB#8600 (1.28.0): archive columns and computed columns -----------------------------------------------

    /// <summary>The column methods of 1.28.0 on Archive (AB#8600), one per remaining streamData mutation.</summary>
    private static readonly string[] ColumnMethodIds =
    [
        "AddColumn-1", "AddComputedColumn-1", "RemoveComputedColumn-1", "RepairComputedColumn-1", "RetryComputedColumnBackfill-1",
        "UpdateComputedColumnFormula-1"
    ];

    /// <summary>
    ///     AB#8600: the six column mutations (addComputedColumn, addArchiveColumn, removeComputedColumn,
    ///     updateComputedColumnFormula, retryComputedColumnBackfill, repairComputedColumn) as instance methods of the abstract
    ///     Archive, with their arguments and answers, role StreamDataAdmin, the error codes of the archive methods and synchronous
    ///     execution (the backfills run as background jobs, as with the mutations).
    /// </summary>
    [Fact]
    public async Task ColumnMethods_CarryTheContractOfTheMutations()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var archive = compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!.ToDictionary(m => m.MethodId);
        Assert.All(ColumnMethodIds, id => Assert.True(archive.ContainsKey(id), id));
        var columns = ColumnMethodIds.Select(id => archive[id]).ToList();

        static (string, AttributeValueTypesDto, bool)[] Parameters(CkMethodDto m) =>
            (m.Parameters ?? []).Select(p => (p.Name, p.ValueType, p.IsOptional)).ToArray();

        Assert.Equal(
            [("name", AttributeValueTypesDto.String, false), ("formula", AttributeValueTypesDto.String, false),
             ("resultType", AttributeValueTypesDto.Enum, false), ("indexed", AttributeValueTypesDto.Boolean, true)],
            Parameters(archive["AddComputedColumn-1"]));
        Assert.Equal("CkComputedColumnResultType",
            archive["AddComputedColumn-1"].Parameters!.Single(p => p.Name == "resultType").ValueCkEnumId!.ElementId.Name);
        Assert.Equal([("path", AttributeValueTypesDto.String, false), ("indexed", AttributeValueTypesDto.Boolean, true)],
            Parameters(archive["AddColumn-1"]));
        Assert.Equal([("name", AttributeValueTypesDto.String, false)], Parameters(archive["RemoveComputedColumn-1"]));
        Assert.Equal([("name", AttributeValueTypesDto.String, false), ("formula", AttributeValueTypesDto.String, false)],
            Parameters(archive["UpdateComputedColumnFormula-1"]));
        Assert.Equal([("name", AttributeValueTypesDto.String, false)], Parameters(archive["RetryComputedColumnBackfill-1"]));
        Assert.Equal(
            [("name", AttributeValueTypesDto.String, false), ("from", AttributeValueTypesDto.DateTime, true),
             ("to", AttributeValueTypesDto.DateTime, true)],
            Parameters(archive["RepairComputedColumn-1"]));

        foreach (var id in new[] { "AddComputedColumn-1", "AddColumn-1", "RemoveComputedColumn-1", "UpdateComputedColumnFormula-1" })
        {
            Assert.Equal("ArchiveTransitionResult", archive[id].Result!.ValueCkRecordId!.ElementId.Name);
        }

        foreach (var id in new[] { "RetryComputedColumnBackfill-1", "RepairComputedColumn-1" })
        {
            Assert.Equal("RecomputeJobInfo", archive[id].Result!.ValueCkRecordId!.ElementId.Name);
        }

        // idempotent where the mutation is: an existing path / an already queued job is answered as is
        Assert.Equal(["AddColumn-1", "RepairComputedColumn-1", "RetryComputedColumnBackfill-1"],
            columns.Where(m => m.Execution!.Idempotent).Select(m => m.MethodId).Order(StringComparer.Ordinal));
        Assert.All(columns, m =>
        {
            Assert.Equal(CkMethodKindDto.Instance, m.Kind);
            Assert.Equal(["StreamDataAdmin"], m.Authorization!.Roles!);
            Assert.Equal(ArchiveMethodErrorCodes, m.Errors!.Select(e => e.Code).Order(StringComparer.Ordinal));
            Assert.True(m.Execution!.TimeoutSeconds is > 0, m.MethodId);
            Assert.Null(m.Execution.Mode);
            Assert.False(m.ReplacesGenericCreate, m.MethodId);
            Assert.DoesNotContain(m.Parameters ?? [], p => p.Sensitive);
        });

        var jobColumn = compiled.Records!.Single(r => r.RecordId.Name == "RecomputeJobInfo").Attributes!
            .Single(a => a.AttributeName == "ComputedColumnName");
        Assert.True(jobColumn.IsOptional);
        Assert.True(compiled.Attributes!.Single(a => a.AttributeId.Name == "ArchiveMethod.ComputedColumnName").IsRuntimeState);
    }

    /// <summary>
    ///     AB#8600: 1.28.0 against 1.27.0 (the same sources without the column methods and RecomputeJobInfo.ComputedColumnName)
    ///     is a Minor without acknowledgement: new methods (row M1) and an optional record attribute (row R1).
    /// </summary>
    [Fact]
    public async Task StreamData_1_28_0_AgainstThe_1_27_0_Release_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.27.0", (path, yaml) =>
            path == "ckModel.yaml" ? SetVersion(yaml, "1.27.0") : WithoutStreamData_1_28_0(path, yaml));
        var compiled = await CompileStreamDataAsync(baseline);
        Assert.DoesNotContain(compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!,
            m => ColumnMethodIds.Contains(m.MethodId));
        Assert.Contains(compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!,
            m => m.MethodId == "RedactHiddenColumns-1");
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.27.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.Level == CkSemVerLevel.Major);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }

    /// <summary>The YAML up to (not including) the line that starts with <paramref name="marker" />.</summary>
    private static string CutFrom(string yaml, string marker)
    {
        var index = yaml.IndexOf("\n" + marker, StringComparison.Ordinal);
        Assert.True(index >= 0, $"marker '{marker}' not found");
        return yaml[..(index + 1)];
    }

    /// <summary>
    ///     AB#8598: 1.24.0 against 1.23.0 (ckLanguage 2, the same sources without the methods and their records) is a Minor
    ///     without acknowledgement: methods and records are additions only.
    /// </summary>
    [Fact]
    public async Task StreamData_1_24_0_AgainstTheMethodlessRelease_1_23_0_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.23.0", (path, yaml) => path == "ckModel.yaml"
            ? SetVersion(yaml, "1.23.0")
            : MethodOnlyFiles.Contains(path)
                ? RemoveElementsOf(yaml)
                : RemoveMethods(yaml));
        var compiled = await CompileStreamDataAsync(baseline);
        Assert.Equal(2, compiled.EffectiveCkLanguage);
        Assert.All(compiled.Types!, t => Assert.True(t.Methods is null || t.Methods.Count == 0, t.TypeId.Name));
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.23.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.Level == CkSemVerLevel.Major);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }

    // ---------- 1.29.0: redaction against the confirmed columns -------------------------------------------------------

    /// <summary>
    ///     RedactHiddenColumns-2 carries the contract of -1 (role, confirmation, result, errors) plus the required
    ///     expectedColumns and the error for a changed column set. It is not idempotent, so that a retry with an idempotency
    ///     key is answered from the stored result. -1 keeps its contract and is marked deprecated.
    /// </summary>
    [Fact]
    public async Task RedactHiddenColumns2_RequiresTheConfirmedColumns_AndDeclaresTheChangedSetError()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var archive = compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!.ToDictionary(m => m.MethodId);
        var v1 = archive["RedactHiddenColumns-1"];
        var v2 = archive["RedactHiddenColumns-2"];

        Assert.Equal(CkMethodKindDto.Instance, v2.Kind);
        Assert.Equal(
            [("confirmDataLoss", AttributeValueTypesDto.Boolean, false), ("expectedColumns", AttributeValueTypesDto.StringArray, false)],
            v2.Parameters!.Select(p => (p.Name, p.ValueType, p.IsOptional)).ToArray());
        Assert.DoesNotContain(v2.Parameters!, p => p.Sensitive);
        Assert.Equal("ArchiveRedactionResult", v2.Result!.ValueCkRecordId!.ElementId.Name);
        Assert.Equal(["StreamDataAdmin"], v2.Authorization!.Roles!);
        Assert.Contains("DESTRUCTIVE", v2.Description, StringComparison.Ordinal);
        Assert.Equal(v1.Errors!.Select(e => e.Code).Append("STREAMDATA_REDACTION_COLUMNS_CHANGED").Order(StringComparer.Ordinal),
            v2.Errors!.Select(e => e.Code).Order(StringComparer.Ordinal));
        Assert.False(v2.Execution!.Idempotent);
        Assert.Equal(v1.Execution!.TimeoutSeconds, v2.Execution.TimeoutSeconds);
        Assert.Null(v2.Execution.Mode);

        Assert.Single(v1.Parameters!);
        Assert.Contains("DEPRECATED", v1.Description, StringComparison.Ordinal);
        Assert.Contains("RedactHiddenColumns-2", v1.Description, StringComparison.Ordinal);
    }

    /// <summary>
    ///     1.29.0 against 1.28.0 (the same sources without RedactHiddenColumns-2 and the deprecation note of -1) is a Minor
    ///     without acknowledgement: a method added (row M1) and a description changed (row M14). Adding the parameter and the
    ///     error code to -1 instead would be a Major (rows M3/M8).
    /// </summary>
    [Fact]
    public async Task StreamData_1_29_0_AgainstThe_1_28_0_Release_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.28.0", (path, yaml) =>
            path == "ckModel.yaml" ? SetVersion(yaml, "1.28.0") : WithoutStreamData_1_29_0(path, yaml));
        var compiled = await CompileStreamDataAsync(baseline);
        var methods = compiled.Types!.Single(t => t.TypeId.Name == "Archive").Methods!;
        Assert.DoesNotContain(methods, m => m.MethodId == "RedactHiddenColumns-2");
        Assert.Contains(methods, m => m.MethodId == "AddColumn-1");
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.28.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.Level == CkSemVerLevel.Major);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }
    // ---------- 1.30.0: asynchronous recompute and backfill ----------------------------------------------------------------

    /// <summary>
    ///     AB#9056: Recompute-2 and BackfillFromSource-2 carry the contract of -1 (parameters, role, result) with
    ///     execution.mode async, an accept timeout and the added error STREAMDATA_RECOMPUTE_FAILED for a job that ended Failed.
    ///     The -1 versions keep their contract (synchronous) and are marked deprecated with the -2 id.
    /// </summary>
    [Fact]
    public async Task RecomputeAndBackfill2_AreAsync_AndDeprecateTheSyncVersions()
    {
        var compiled = await CompileStreamDataAsync(RealStreamDataSource());
        var rollup = compiled.Types!.Single(t => t.TypeId.Name == "RollupArchive").Methods!.ToDictionary(m => m.MethodId);

        foreach (var (v1Id, v2Id) in new[] { ("Recompute-1", "Recompute-2"), ("BackfillFromSource-1", "BackfillFromSource-2") })
        {
            var v1 = rollup[v1Id];
            var v2 = rollup[v2Id];

            Assert.Equal(CkMethodKindDto.Instance, v2.Kind);
            Assert.Equal((v1.Parameters ?? []).Select(p => (p.Name, p.ValueType, p.IsOptional)),
                (v2.Parameters ?? []).Select(p => (p.Name, p.ValueType, p.IsOptional)));
            Assert.Equal("RecomputeJobInfo", v2.Result!.ValueCkRecordId!.ElementId.Name);
            Assert.Equal(["StreamDataAdmin"], v2.Authorization!.Roles!);
            // no right widened: the default data access (write grant on the rollup), as -1
            Assert.Equal(CkMethodAuthorization.Resolve(v1.Authorization), CkMethodAuthorization.Resolve(v2.Authorization));
            Assert.Equal(CkMethodDataAccessDto.Write, CkMethodAuthorization.Resolve(v2.Authorization));
            Assert.Equal(v1.Errors!.Select(e => e.Code).Append("STREAMDATA_RECOMPUTE_FAILED").Order(StringComparer.Ordinal),
                v2.Errors!.Select(e => e.Code).Order(StringComparer.Ordinal));
            Assert.Equal(CkMethodModes.Async, v2.Execution!.Mode);
            Assert.False(v2.Execution.Idempotent);
            Assert.Equal(30, v2.Execution.TimeoutSeconds); // bounds the accept step only (row M19, OD-5)

            Assert.Null(v1.Execution!.Mode);
            Assert.Contains("DEPRECATED (1.30.0)", v1.Description, StringComparison.Ordinal);
            Assert.Contains(v2Id, v1.Description, StringComparison.Ordinal);
            Assert.DoesNotContain("DEPRECATED", v2.Description, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     AB#9056: 1.30.0 against 1.29.0 (the same sources without the -2 methods and the deprecation notes of -1) is a Minor
    ///     without acknowledgement: methods added (row M1) and descriptions changed (row M14). Switching -1 to async instead
    ///     would be a Major (row M19).
    /// </summary>
    [Fact]
    public async Task StreamData_1_30_0_AgainstThe_1_29_0_Release_IsAMinor_WithoutAcknowledgement()
    {
        var baseline = CopyStreamData("streamdata-1.29.0", (path, yaml) =>
            path == "ckModel.yaml" ? SetVersion(yaml, "1.29.0") : WithoutStreamData_1_30_0(path, yaml));
        var compiled = await CompileStreamDataAsync(baseline);
        var methods = compiled.Types!.Single(t => t.TypeId.Name == "RollupArchive").Methods!;
        Assert.DoesNotContain(methods, m => m.MethodId is "Recompute-2" or "BackfillFromSource-2");
        Assert.Contains(methods, m => m.MethodId == "Recompute-1");
        // The model's own minimum; the compiled value is raised by System 2.11.0 (see the test above).
        Assert.Equal("3.5.1", CkEngineVersion.GetRequiredMinEngineVersion(compiled));
        await _fixture.Services.GetRequiredService<ICatalogService>().PublishAsync(InMemoryPublishedCatalog.Name, compiled,
            new OriginFileResolver(baseline), isForced: true);

        var result = await RunGateAsync(RealStreamDataSource());

        Assert.Empty(Errors(result));
        Assert.Contains("1.29.0", result.Verdict!.BaselineId.ToString());
        Assert.Equal(CkSemVerLevel.Minor, result.Verdict.RequiredLevel);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.Level == CkSemVerLevel.Major);
        Assert.DoesNotContain(result.Verdict.ClassifiedChanges, c => c.RequiresAcknowledge);
    }
}
