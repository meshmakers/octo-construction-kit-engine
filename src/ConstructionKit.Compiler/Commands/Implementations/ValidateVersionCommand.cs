using System.Text;
using Meshmakers.Common.CommandLineParser;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.SemVer;
using Meshmakers.Octo.ConstructionKit.Contracts.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.ModelCatalogs;
using Meshmakers.Octo.ConstructionKit.Engine.SemVer;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.ConstructionKit.Compiler.Commands.Implementations;

/// <summary>
///     Validates that the version declared in <c>ckModel.yaml</c> honestly reflects the changes
///     made since the last published version of the model. The command never writes to the model
///     sources; with <c>--changelog</c> it additionally maintains a <c>CHANGELOG.md</c> next to
///     <c>ckModel.yaml</c>. Validation is a read operation: without <c>-lcr</c> it does not write into a catalog
///     other builds read (AB#5434). Successfully validated packages are registered in a <b>per-run working copy</b> of the local
///     file system catalog (removed at the end of the run) — or, when <c>-lcr</c> names a root explicitly, in that
///     root — so later packages of the same invocation can depend on versions introduced by the same commit. The
///     output names every catalog write of the run.
/// </summary>
internal class ValidateVersionCommand : CkcCommand
{
    private const string MetadataFileName = "ckModel.yaml";

    private readonly ICatalogService _catalogService;
    private readonly ICompilerService _compilerService;
    private readonly ICkSerializer _ckSerializer;
    private readonly ICkCompatibilityVerdictService _verdictService;
    private readonly ICkChangelogGenerator _changelogGenerator;
    private readonly ICkBaselineResolver _baselineResolver;
    private readonly IOptions<LocalFileSystemCatalogOptions> _localCatalogOptions;

    private readonly IArgument _pathArg;
    private readonly IArgument _catalogArg;
    private readonly IArgument _outputArg;
    private readonly IArgument _refreshArg;
    private readonly IArgument _changelogArg;
    private readonly IArgument _requireMigrationArg;
    private readonly IArgument _requireCollectedFragmentsArg;
    private readonly IArgument _applyArg;
    private readonly IArgument _localCatalogEnabled;
    private readonly IArgument _localCatalogRoot;

    public ValidateVersionCommand(ILogger<ValidateVersionCommand> logger, IOptions<OctoToolOptions> options,
        ICatalogService catalogService, ICompilerService compilerService, ICkSerializer ckSerializer,
        ICkCompatibilityVerdictService verdictService, ICkChangelogGenerator changelogGenerator,
        IOptions<LocalFileSystemCatalogOptions> localCatalogOptions, ICkBaselineResolver baselineResolver)
        : base(logger, "ValidateVersion",
            "Validates that the declared construction kit model version reflects the changes since the last published version",
            options)
    {
        _catalogService = catalogService;
        _compilerService = compilerService;
        _ckSerializer = ckSerializer;
        _verdictService = verdictService;
        _changelogGenerator = changelogGenerator;
        _localCatalogOptions = localCatalogOptions;
        _baselineResolver = baselineResolver;

        _pathArg = CommandArgumentValue.AddArgument("p", "path",
            ["Root path(s) of construction kit model directories. Multiple paths are validated in the given order (dependency order)."],
            true, 1, true);

        _catalogArg = CommandArgumentValue.AddArgument("cn", "catalogName",
            [
                "Restricts baseline retrieval and the dependency-existence check to the named catalog.",
                "By default, all readable catalogs are queried. The baseline is the newest version of the declared",
                "major (a new major: the newest version of the previous major line); local catalog entries at or",
                "above the declared version are never the baseline.",
                "Note: compile-stage dependency resolution still searches all catalogs — isolate a",
                "stale local catalog via -lcr <empty-dir> (or disable it with -lce false)."
            ],
            false, 1);

        _outputArg = CommandArgumentValue.AddArgument("o", "output",
            ["Additionally writes the validation report as Markdown to the given file (e.g. for PR comments)."],
            false, 1);

        _refreshArg = CommandArgumentValue.AddArgument("rf", "refresh",
            ["Forces a catalog cache refresh before the baseline is determined. Recommended for CI runs."], 0);

        _changelogArg = CommandArgumentValue.AddArgument("cl", "changelog",
            [
                "Writes/updates the section of the declared version in CHANGELOG.md next to ckModel.yaml. Only runs after successful validation.",
                "Changelog fragments of the repository (changelog.d/AB<id>-<slug>.md) whose 'target:' line names this",
                "CHANGELOG.md are written into the new section and deleted."
            ],
            0);

        _requireCollectedFragmentsArg = CommandArgumentValue.AddArgument("rcf", "requireCollectedFragments",
            [
                "Escalates changelog fragments that wait for the model from a warning to an error: OCTO-CK106 (the",
                "declared version is already published) and OCTO-CK108 (the declared version is not published yet and",
                "the run does not collect them with --changelog). For the run that publishes the models."
            ], 0);

        _requireMigrationArg = CommandArgumentValue.AddArgument("rmm", "requireMigrationForMajor",
            ["Escalates a missing migration for a required major bump from a warning to an error."], 0);

        _applyArg = CommandArgumentValue.AddArgument("ap", "apply",
            [
                "Writes the minimum valid version into the modelId of ckModel.yaml for every package that fails with",
                "OCTO-CK100 (declared version too low) and nothing else. Prints 'old -> new' per package. Never lowers a",
                "version and never writes when the verdict is already valid, on a downgrade (OCTO-CK101), on a missing or",
                "stale acknowledgement (OCTO-CK203/204) or on a compile error. A dependency range that excludes a newer",
                "major is reported as 'not reconciled automatically' and never changed. The build itself never rewrites",
                "ckModel.yaml."
            ], 0);

        _localCatalogEnabled = CommandArgumentValue.AddArgument("lce", "localCatalogEnabled",
            ["Enable or disable the local Construction Kit Library catalog"], false, 1);

        _localCatalogRoot = CommandArgumentValue.AddArgument("lcr", "localCatalogRoot",
            ["Root path of the local Construction Kit Library catalog for this invocation only (not persisted)"],
            false, 1);
    }

    public override async Task Execute()
    {
        await base.Execute();

        Logger.LogInformation("Validating construction kit model version(s)");

        var rootPaths = CommandArgumentValue.GetArgumentValue(_pathArg).Values.ToList();
        var catalogName = CommandArgumentValue.IsArgumentUsed(_catalogArg)
            ? CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_catalogArg)
            : null;
        var outputFilePath = CommandArgumentValue.IsArgumentUsed(_outputArg)
            ? CommandArgumentValue.GetArgumentScalarValueOrDefault<string>(_outputArg)
            : null;
        var writeChangelog = CommandArgumentValue.IsArgumentUsed(_changelogArg);
        var requireMigrationForMajor = CommandArgumentValue.IsArgumentUsed(_requireMigrationArg);
        var apply = CommandArgumentValue.IsArgumentUsed(_applyArg);
        _requireCollectedFragments = CommandArgumentValue.IsArgumentUsed(_requireCollectedFragmentsArg);

        if (CommandArgumentValue.IsArgumentUsed(_localCatalogEnabled))
        {
            var isEnabled = CommandArgumentValue.GetArgumentScalarValueOrDefault<bool>(_localCatalogEnabled);
            Logger.LogInformation("Local Construction Kit catalog is {Status}", isEnabled ? "enabled" : "disabled");
            _localCatalogOptions.Value.IsEnabled = isEnabled;
        }

        if (CommandArgumentValue.IsArgumentUsed(_localCatalogRoot))
        {
            _localCatalogOptions.Value.ApplyRootPath(
                CommandArgumentValue.GetArgumentScalarValue<string>(_localCatalogRoot));
        }

        // AB#5434: without an explicit -lcr the sibling registration must not write into the catalog other builds read
        // (it used to lift the model's latest version there and shadow the remote catalogs). It goes to a per-run copy.
        _perRunCatalogDescription = null;
        PerRunLocalCatalogScope? perRunCatalog = null;
        if (!CommandArgumentValue.IsArgumentUsed(_localCatalogRoot) && _localCatalogOptions.Value.IsEnabled)
        {
            perRunCatalog = PerRunLocalCatalogScope.Create(_localCatalogOptions.Value);
            _perRunCatalogDescription =
                $"per-run working copy of the local catalog at '{perRunCatalog.OriginalRootPath}', removed at the end of the run";
        }

        try
        {
            await ExecuteCoreAsync(rootPaths, catalogName, outputFilePath, writeChangelog, requireMigrationForMajor,
                apply);
        }
        finally
        {
            perRunCatalog?.Dispose();
        }
    }

    private string? _perRunCatalogDescription;

    /// <summary>
    ///     --requireCollectedFragments: waiting changelog fragments (OCTO-CK106, OCTO-CK108) are errors instead of warnings.
    /// </summary>
    private bool _requireCollectedFragments;

    private async Task ExecuteCoreAsync(List<string> rootPaths, string? catalogName, string? outputFilePath,
        bool writeChangelog, bool requireMigrationForMajor, bool apply)
    {
        if (CommandArgumentValue.IsArgumentUsed(_refreshArg))
        {
            try
            {
                if (catalogName != null)
                {
                    Logger.LogInformation("Refreshing catalog cache of '{CatalogName}'", catalogName);
                    await _catalogService.RefreshCatalogCacheAsync(catalogName, forceRefresh: true);
                }
                else
                {
                    Logger.LogInformation("Refreshing all catalog caches");
                    await _catalogService.RefreshAllCatalogCachesAsync(forceRefresh: true);
                }
            }
            catch (ModelCatalogException ex)
            {
                // An unknown --catalogName (or other catalog-configuration problem) is a caller error,
                // not an internal fault: fail with a clean, actionable one-line message instead of the
                // raw stack trace the Runner's generic exception handler would emit. The Runner surfaces
                // ModelValidationException as a single-line error with a non-zero exit code.
                throw new ModelValidationException(
                    $"Catalog cache refresh failed: {ex.Message} Available catalogs: {DescribeAvailableCatalogs()}.", ex);
            }
        }

        var markdownReport = new StringBuilder("# Construction Kit SemVer Validation Report\n");
        var failures = new List<string>();

        // Models validated earlier in THIS invocation, keyed by model name. Paths are passed in
        // dependency order, so a later package may depend on a version that is introduced by an
        // earlier package of the same commit and is therefore not published to any catalog yet
        // (it gets published DURING the subsequent build). Without this, every same-commit
        // dependency bump dies with a false OCTO-CK103.
        var validatedSiblings = new Dictionary<string, CkModelId>(StringComparer.Ordinal);

        foreach (var rootPath in rootPaths)
        {
            try
            {
                var packageErrors = await ValidatePackageAsync(rootPath, catalogName, writeChangelog,
                    requireMigrationForMajor, markdownReport, validatedSiblings, apply);
                failures.AddRange(packageErrors);
            }
            catch (Exception ex) when (ex is CompilerException or ModelParseException or CkModelException
                                           or ModelCatalogException)
            {
                // Keep validating the remaining packages so that the report is comprehensive;
                // the collected failures fail the command at the end. These are expected
                // validation-type failures — emit a clean one-line error at default verbosity and
                // keep the full exception (stack trace) for --verbosity Detailed only.
                var message = $"'{rootPath}': {ex.Message}";
                Logger.LogError("Validation of construction kit at '{RootPath}' failed: {Message}", rootPath,
                    ex.Message);
                Logger.LogDebug(ex, "Validation of construction kit at '{RootPath}' failed", rootPath);
                markdownReport.Append($"\n## {rootPath} — ERROR\n\n{ex.Message}\n");
                failures.Add(message);
            }
        }

        if (outputFilePath != null)
        {
            var outputDirectory = Path.GetDirectoryName(Path.GetFullPath(outputFilePath));
            if (!string.IsNullOrEmpty(outputDirectory))
            {
                Directory.CreateDirectory(outputDirectory);
            }

            await File.WriteAllTextAsync(outputFilePath, markdownReport.ToString());
            Logger.LogInformation("Markdown report written to '{OutputFilePath}'", outputFilePath);
        }

        if (failures.Count > 0)
        {
            throw new ModelValidationException(
                $"Construction kit version validation failed for {failures.Count} finding(s):{Environment.NewLine} - " +
                string.Join($"{Environment.NewLine} - ", failures));
        }

        Logger.LogInformation("Construction kit model version(s) valid");
    }

    private async Task<List<string>> ValidatePackageAsync(string rootPath, string? catalogName, bool writeChangelog,
        bool requireMigrationForMajor, StringBuilder markdownReport,
        Dictionary<string, CkModelId> validatedSiblings, bool apply = false, string? appliedNote = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var notes = new List<string>();
        if (appliedNote != null)
        {
            notes.Add(appliedNote);
        }

        // 1. Read ckModel.yaml — name, declared version, dependency ranges
        var metadataFilePath = Path.Combine(rootPath, MetadataFileName);
        if (!File.Exists(metadataFilePath))
        {
            throw new CompilerException($"Metadata file '{metadataFilePath}' does not exist.", new OperationResult());
        }

        var operationResult = new OperationResult();
        CkMetaRootDto meta;
        await using (var metadataStream = File.OpenRead(metadataFilePath))
        {
            meta = await _ckSerializer.DeserializeMetaAsync(metadataStream, metadataFilePath, operationResult);
        }

        if (operationResult.HasErrors || operationResult.HasFatalErrors)
        {
            throw new CompilerException($"Error reading metadata file '{metadataFilePath}'.", operationResult);
        }

        var modelName = meta.ModelId.Name;
        var declaredVersion = meta.ModelId.Version;
        Logger.LogInformation("Validating version of construction kit model '{ModelName}' at '{RootPath}'",
            modelName, rootPath);

        // 1a. Changelog fragments of the repository (changelog.d/): every fragment is checked, as the shared collector
        //     does; the fragments whose target is this model's CHANGELOG.md go into the section of the declared version.
        var fragments = ReadModelFragments(rootPath, modelName, errors);
        if (errors.Count > 0)
        {
            WriteReport(markdownReport, modelName, rootPath, null, declaredVersion, null, [], errors, warnings, notes);
            return errors.Select(e => $"{modelName}: {e}").ToList();
        }

        // 2. Determine the baseline (AB#5450): the newest version of the declared major (a new major: the newest
        //    version of the previous major line), never a local entry at or above the declared version.
        var baseline = await _baselineResolver.ResolveAsync(modelName, declaredVersion, catalogName);
        AddBaselineNotes(baseline, notes);
        if (apply)
        {
            await AddUnreconciledMajorsAsync(meta, modelName, catalogName, warnings);
        }

        if (baseline.Baseline == null)
        {
            if (baseline.SourceUnreachable)
            {
                errors.Add(
                    $"OCTO-CK102: The baseline for model '{modelName}' could not be determined because the catalog " +
                    "source was unreachable during the last cache refresh. Check network/VPN connectivity and the " +
                    "catalog configuration, then retry with --refresh. Validation is not skipped silently.");
                WriteReport(markdownReport, modelName, rootPath, null, declaredVersion, null, [], errors, warnings, notes);
                return errors.Select(e => $"{modelName}: {e}").ToList();
            }

            // First publication: any version is valid — the declared version is the starting point
            notes.Add("First publication — the model exists in no catalog yet; the declared version is the baseline.");
            await AddFragmentFindingsAsync(rootPath, declaredVersion, fragments, writeChangelog, errors, warnings);
            if (AddStaleAcknowledgementsOnFirstPublication(meta, modelName, errors) || errors.Count > 0)
            {
                WriteReport(markdownReport, modelName, rootPath, null, declaredVersion, null, [], errors, warnings, notes);
                return errors.Select(e => $"{modelName}: {e}").ToList();
            }

            await RegisterValidatedSiblingAsync(rootPath, modelName, declaredVersion, null, validatedSiblings,
                warnings, notes);
            WriteReport(markdownReport, modelName, rootPath, null, declaredVersion, null, [], errors, warnings, notes);

            if (writeChangelog)
            {
                await WriteChangelogAsync(rootPath, declaredVersion, CkSemVerLevel.None, [],
                    "Initial publication.", fragments: fragments);
            }

            return [];
        }

        var publishedModelId = baseline.Baseline;
        if (baseline.SourceUnreachable)
        {
            warnings.Add(
                "At least one catalog source was unreachable during the last cache refresh — the baseline " +
                $"'{publishedModelId.FullName}' may be stale. Retry with --refresh once the source is reachable.");
        }

        // 3. Dependency existence check (FR-9) — run BEFORE loading the baseline and compiling. An
        //    unsatisfiable dependency range otherwise aborts the in-memory compile with a raw
        //    ModelValidationException before OCTO-CK103 can be emitted. On failure we skip
        //    compile/diff for this package, write a clean report and continue with the next package.
        await CheckDependenciesAsync(meta, modelName, catalogName, errors, validatedSiblings, notes);
        if (errors.Count > 0)
        {
            WriteReport(markdownReport, modelName, rootPath, baseline, declaredVersion, null, [],
                errors, warnings, notes);
            return errors.Select(e => $"{modelName}: {e}").ToList();
        }

        // 4. Compile the current model in-memory (validation always runs against the compiled,
        //    canonically sorted model, never against raw source YAMLs)
        var compileOperationResult = new OperationResult();
        var current = await _compilerService.CompileInMemoryAsync(rootPath, compileOperationResult);

        // 5. Load the baseline, diff, classify and validate the declared version (AB#6294: the shared verdict
        //    service, also used by the compile gate)
        var verdict = await _verdictService.EvaluateAsync(baseline, current, catalogName);
        var classifiedChanges = verdict.ClassifiedChanges;
        var requiredLevel = verdict.RequiredLevel;
        var validationResult = verdict.Validation;

        // 6. Report the validation verdict and reconcile migrations for major bumps
        switch (validationResult.Verdict)
        {
            case CkSemVerVerdict.VersionTooLow:
                errors.Add(
                    $"OCTO-CK100: Declared version {declaredVersion} of model '{modelName}' does not satisfy the " +
                    $"required {CkModelChangeFormatter.GetLevelLabel(requiredLevel)} bump over published version " +
                    $"{publishedModelId.Version}. Raise the version in ckModel.yaml to at least {validationResult.MinimumVersion} " +
                    $"(modelId: {modelName}-{validationResult.MinimumVersion}).");
                break;
            case CkSemVerVerdict.Downgrade:
                errors.Add(
                    $"OCTO-CK101: Declared version {declaredVersion} of model '{modelName}' is lower than the " +
                    $"published version {publishedModelId.Version}. Downgrades are not allowed.");
                break;
            case CkSemVerVerdict.ValidBumpWithoutStructuralChange:
                notes.Add("Version bump without structural model change (e.g. a semantic change) — legitimate.");
                break;
            case CkSemVerVerdict.Valid when baseline.IsFromLowerMajor && requiredLevel < CkSemVerLevel.Major:
                notes.Add(
                    $"Valid major bump without structural need: the changes against {publishedModelId.FullName} only " +
                    $"require a {CkModelChangeFormatter.GetLevelLabel(requiredLevel)} bump.");
                break;
        }

        AddRenameHints(classifiedChanges, warnings);

        // AB#6295: the acknowledge rule (OCTO-CK203/204), shared with the compile gate. Never lowers a level.
        // AB#7894: a rebuild of the published release of the declared version is not judged again (same rule as the
        // compile gate and the publish gate's no-op for an equivalent re-publish).
        var acknowledgement = verdict.Acknowledgement;
        var isRebuildOfPublishedRelease = CkPublishedRelease.IsRebuild(verdict);
        if (isRebuildOfPublishedRelease)
        {
            notes.Add(CkPublishedRelease.FormatRebuildLine(verdict));
            if (writeChangelog)
            {
                notes.Add($"CHANGELOG not written: '{publishedModelId.FullName}' is already published; its section stays as released.");
            }

            if (fragments.Count > 0)
            {
                // An error with --changelog (it cannot write them) or --requireCollectedFragments (the publishing run);
                // otherwise a warning: a branch may add a fragment before the version bump that collects it
                (writeChangelog || _requireCollectedFragments ? errors : warnings).Add(
                    $"OCTO-CK106: {fragments.Count} changelog fragment(s) target the CHANGELOG.md of model '{modelName}' " +
                    $"({fragments.PathList}), but the declared version {declaredVersion} is already published and its " +
                    "section is never rewritten. Raise the version in ckModel.yaml; --changelog then writes the " +
                    "fragments into the section of the new version.");
            }
            if (!CkPublishedRelease.HaveSameAcknowledgements(verdict.BaselineModel, current))
            {
                warnings.Add(CkPublishedRelease.FormatAcknowledgementsDifferLine(verdict.BaselineId));
            }
        }
        else
        {
            var publishedRelease = CkPublishedRelease.IsDeclaredVersionPublished(baseline) ? baseline.Baseline : null;
            foreach (var (code, text) in CkAcknowledgementFormatter.GetFindings(acknowledgement, modelName,
                         publishedRelease))
            {
                errors.Add($"{code}: {text}");
            }
        }

        // AB#4467: --apply. Only a version that is merely too low (OCTO-CK100 and no other finding) is fixed; the
        // file is rewritten before the report, then the package is validated again against the new version.
        if (apply && validationResult.Verdict == CkSemVerVerdict.VersionTooLow && errors.Count == 1 &&
            errors[0].StartsWith("OCTO-CK100", StringComparison.Ordinal))
        {
            var applied = await TryApplyMinimumVersionAsync(metadataFilePath, modelName, declaredVersion,
                validationResult.MinimumVersion);
            if (applied)
            {
                return await ValidatePackageAsync(rootPath, catalogName, writeChangelog, requireMigrationForMajor,
                    markdownReport, validatedSiblings, apply: false,
                    appliedNote: $"Applied: {MetadataFileName} version {declaredVersion} → {validationResult.MinimumVersion} " +
                                 $"(modelId: {modelName}-{validationResult.MinimumVersion}).");
            }

            errors.Add($"The version in '{metadataFilePath}' could not be rewritten automatically: no single " +
                       $"'modelId: {modelName}-<version>' line found. Edit the file by hand.");
        }

        // Migration reconciliation (FR-10). Skip it while the declared version itself is still wrong
        // (too low, or a downgrade): OCTO-CK100/OCTO-CK101 already tell the developer to raise the
        // version, and reconciling here would name the *declared* version as the missing migration's
        // toVersion while OCTO-CK100 simultaneously demands a higher minimum — a contradictory hint.
        // Once the version is corrected the reconciliation re-runs against the right toVersion.
        if (requiredLevel == CkSemVerLevel.Major
            && validationResult.Verdict is not (CkSemVerVerdict.VersionTooLow or CkSemVerVerdict.Downgrade))
        {
            var hasMigrationForDeclaredVersion = HasMigrationForVersion(current, declaredVersion);
            if (!hasMigrationForDeclaredVersion)
            {
                var breakingChanges = classifiedChanges
                    .Where(c => c.Level == CkSemVerLevel.Major)
                    .Select(c => CkModelChangeFormatter.Format(c.Change))
                    .ToList();
                var breakingList = string.Join($"{Environment.NewLine}    ", breakingChanges);
                var migrationMessage =
                    $"The diff requires a major bump but no migration with toVersion {declaredVersion} exists. " +
                    $"Breaking changes:{Environment.NewLine}    {breakingList}";
                if (requireMigrationForMajor)
                {
                    errors.Add($"OCTO-CK104: {migrationMessage}");
                }
                else
                {
                    warnings.Add($"{migrationMessage}{Environment.NewLine}  A schema-only major without migrations " +
                                 "is allowed (no-migrations bridge); add a migration if runtime data must be transformed.");
                }
            }
        }

        // 8a. Changelog fragments of this model: refuse an existing section of the declared version (a second run would
        //     replace it and lose the text collected before), or note that --changelog collects them
        if (!isRebuildOfPublishedRelease)
        {
            await AddFragmentFindingsAsync(rootPath, declaredVersion, fragments, writeChangelog, errors, warnings);
        }

        // 9. Register the package for sibling dependency resolution of later packages in this run
        if (errors.Count == 0)
        {
            await RegisterValidatedSiblingAsync(rootPath, modelName, declaredVersion, current, validatedSiblings,
                warnings, notes);
        }

        // 10. Emit the report
        WriteReport(markdownReport, modelName, rootPath, baseline, declaredVersion, validationResult,
            classifiedChanges, errors, warnings, notes, acknowledgement);

        // 11. Only on success and --changelog: write/replace the section of the declared version. Never for a rebuild of
        //     the published release (AB#7894): diffed against itself it has no changes, and its section stays as released.
        if (errors.Count == 0 && writeChangelog && !isRebuildOfPublishedRelease)
        {
            var note = validationResult.Verdict == CkSemVerVerdict.ValidBumpWithoutStructuralChange
                ? "Version bump without structural model change."
                : null;
            await WriteChangelogAsync(rootPath, declaredVersion, requiredLevel, classifiedChanges, note,
                acknowledgement.Acknowledged, fragments);
        }

        return errors.Select(e => $"{modelName}: {e}").ToList();
    }

    /// <summary>
    ///     Verifies (never modifies) that every declared dependency range resolves to a published
    ///     version. A range that no catalog satisfies is additionally checked against the sibling
    ///     packages validated earlier in this invocation: the paths are passed in dependency order,
    ///     so a dependency version introduced by the same commit is legitimate even though it is
    ///     only published during the subsequent build. Adds an OCTO-CK103 finding to
    ///     <paramref name="errors" /> when a range is satisfied by no published version and no
    ///     validated sibling, or OCTO-CK102 when the catalog source was unreachable during the
    ///     last cache refresh. Pinned to <paramref name="catalogName" /> when set, otherwise all
    ///     readable catalogs are queried.
    /// </summary>
    private async Task CheckDependenciesAsync(CkMetaRootDto meta, string modelName, string? catalogName,
        List<string> errors, Dictionary<string, CkModelId> validatedSiblings, List<string> notes)
    {
        foreach (var dependencyRange in meta.Dependencies ?? [])
        {
            var dependencyResult = catalogName != null
                ? await _catalogService.IsExistingAsync(catalogName, dependencyRange)
                : await _catalogService.IsExistingAsync(dependencyRange);
            if (dependencyResult.Exists)
            {
                continue;
            }

            if (validatedSiblings.TryGetValue(dependencyRange.Name, out var siblingModelId)
                && dependencyRange.IsSatisfiedBy(siblingModelId))
            {
                notes.Add(
                    $"Dependency '{dependencyRange.FullName}' is not published yet but satisfied by sibling model " +
                    $"'{siblingModelId.FullName}' validated earlier in this run — it is published during the same build.");
                continue;
            }

            errors.Add(dependencyResult.SourceUnreachable
                ? $"OCTO-CK102: Dependency '{dependencyRange.FullName}' of model '{modelName}' could not be checked " +
                  "because the catalog source was unreachable. Check connectivity and retry with --refresh."
                : $"OCTO-CK103: Dependency range '{dependencyRange.FullName}' of model '{modelName}' is not satisfied " +
                  "by any published version. Publish the dependency first or correct the range in ckModel.yaml.");
        }
    }

    /// <summary>
    ///     Registers a successfully validated package so later packages of the same invocation can
    ///     resolve it as a dependency: records the declared version for the dependency-existence
    ///     check and publishes the compiled model to the local file system catalog (run-isolated in
    ///     CI via -lcr) so the compile stage of dependent packages resolves it. When
    ///     <paramref name="compiledModel" /> is null (first-publication path, which returns before
    ///     the regular compile step) the model is compiled in-memory first; a compile failure only
    ///     produces a warning — the dependent package then reports the actionable finding itself.
    /// </summary>
    private async Task RegisterValidatedSiblingAsync(string rootPath, string modelName, CkVersion declaredVersion,
        CkCompiledModelRoot? compiledModel, Dictionary<string, CkModelId> validatedSiblings, List<string> warnings,
        List<string> notes)
    {
        var modelId = new CkModelId(modelName, declaredVersion);
        validatedSiblings[modelName] = modelId;

        if (!_localCatalogOptions.Value.IsEnabled)
        {
            warnings.Add(
                $"The local catalog is disabled — sibling packages of this run cannot compile against '{modelId.FullName}'. " +
                "Enable it (-lce true) when validating dependent packages together.");
            notes.Add("No catalog was written (the local catalog is disabled).");
            return;
        }

        try
        {
            if (compiledModel == null)
            {
                var compileOperationResult = new OperationResult();
                compiledModel = await _compilerService.CompileInMemoryAsync(rootPath, compileOperationResult);
                if (compileOperationResult.HasErrors || compileOperationResult.HasFatalErrors)
                {
                    warnings.Add(
                        $"Model '{modelId.FullName}' could not be compiled for sibling dependency resolution; " +
                        "dependent packages of this run may fail to compile against it.");
                    return;
                }
            }

            var replaced = LocalCatalogHasModelFile(modelId);
            await _catalogService.PublishAsync(LocalFileSystemCatalog.Name, compiledModel,
                new OriginFileResolver(rootPath), isForced: true);
            var target = _perRunCatalogDescription != null
                ? _perRunCatalogDescription
                : $"the local catalog at '{_localCatalogOptions.Value.RootPath}' (chosen with -lcr)";
            notes.Add(
                $"Registered {modelId.FullName} for sibling resolution in {target}; " +
                (replaced ? $"replaced the existing {modelId.FullName} there." : "replaced nothing.") +
                (_perRunCatalogDescription != null ? " Your local catalog was not touched." : ""));
            Logger.LogInformation(
                "Model '{ModelFullName}' registered in the local catalog for sibling dependency resolution",
                modelId.FullName);
        }
        catch (Exception ex) when (ex is CompilerException or ModelParseException or CkModelException
                                       or ModelCatalogException)
        {
            warnings.Add(
                $"Model '{modelId.FullName}' could not be registered for sibling dependency resolution ({ex.Message}); " +
                "dependent packages of this run may fail to compile against it.");
        }
    }

    private bool LocalCatalogHasModelFile(CkModelId modelId) =>
        CkCatalogLayout.ReadRoots.Any(root =>
            File.Exists(Path.Combine(_localCatalogOptions.Value.RootPath, CkCatalogLayout.ModelFilePath(root, modelId))));

    /// <summary>
    ///     Renders the readable catalogs as a comma-separated list for error messages.
    /// </summary>
    private string DescribeAvailableCatalogs()
    {
        var catalogs = _catalogService.GetCatalogList().Select(c => c.Item1).ToList();
        return catalogs.Count > 0 ? string.Join(", ", catalogs) : "<none>";
    }

    private static bool HasMigrationForVersion(CkCompiledModelRoot current, CkVersion declaredVersion)
    {
        var migrations = current.Migrations?.Meta.Migrations;
        if (migrations == null)
        {
            return false;
        }

        foreach (var migration in migrations)
        {
            try
            {
                if (new CkVersion(migration.ToVersion) == declaredVersion)
                {
                    return true;
                }
            }
            catch (ArgumentOutOfRangeException)
            {
                // Malformed migration version — cannot match the declared version
            }
        }

        return false;
    }

    /// <summary>
    ///     A rename is not structurally detectable and appears as remove+add, which correctly
    ///     requires a major bump. When removals and additions of the same element kind occur
    ///     together, hint at this so the developer understands the classification.
    /// </summary>
    private static void AddRenameHints(IReadOnlyList<CkClassifiedModelChange> classifiedChanges, List<string> warnings)
    {
        var byKind = classifiedChanges
            .Where(c => c.Change.ChangeKind is CkModelChangeKind.Added or CkModelChangeKind.Removed)
            .GroupBy(c => c.Change.ElementKind);
        foreach (var kindGroup in byKind)
        {
            var removed = kindGroup.Where(c => c.Change.ChangeKind == CkModelChangeKind.Removed)
                .Select(c => c.Change.ElementId).ToList();
            var added = kindGroup.Where(c => c.Change.ChangeKind == CkModelChangeKind.Added)
                .Select(c => c.Change.ElementId).ToList();
            if (removed.Count > 0 && added.Count > 0)
            {
                warnings.Add(
                    $"Possibly a rename: {kindGroup.Key} removed ({string.Join(", ", removed)}) and added " +
                    $"({string.Join(", ", added)}) in the same diff. A rename is structurally remove+add and " +
                    "correctly requires a major bump.");
            }
        }
    }

    /// <summary>
    ///     AB#6295: a first publication has nothing to compare with, so an acknowledgement of a ckLanguage 2 model is
    ///     stale (OCTO-CK204). Reads the language from the metadata, no compile needed.
    /// </summary>
    private static bool AddStaleAcknowledgementsOnFirstPublication(CkMetaRootDto meta, string modelName,
        List<string> errors)
    {
        if (meta.EffectiveCkLanguage < 2 || meta.Compatibility?.Acknowledge is not { Count: > 0 })
        {
            return false;
        }

        var result = CkAcknowledgementResult.Evaluate([], meta.Compatibility, true);
        foreach (var (code, text) in CkAcknowledgementFormatter.GetFindings(result, modelName))
        {
            errors.Add($"{code}: {text}");
        }

        return errors.Count > 0;
    }

    /// <summary>
    ///     AB#4467: replaces only the version of the <c>modelId</c> line. Returns false when the file does not have
    ///     exactly one such line (nothing is written then).
    /// </summary>
    private async Task<bool> TryApplyMinimumVersionAsync(string metadataFilePath, string modelName,
        CkVersion declaredVersion, CkVersion minimumVersion)
    {
        if (minimumVersion.CompareTo(declaredVersion) <= 0)
        {
            return false;
        }

        try
        {
            if (new FileInfo(metadataFilePath).LinkTarget != null)
            {
                Logger.LogError("'{MetadataFilePath}' is a symbolic link; edit the target by hand.", metadataFilePath);
                return false;
            }

            var bytes = await File.ReadAllBytesAsync(metadataFilePath);
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            if (Array.IndexOf(bytes, (byte)0) >= 0)
            {
                return false; // UTF-16/32: refuse rather than convert the encoding
            }

            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            }
            catch (DecoderFallbackException)
            {
                return false; // not UTF-8: refuse rather than corrupt characters
            }

            if (!CkModelVersionWriter.TryReplaceVersion(text, modelName, minimumVersion, out var updated))
            {
                return false;
            }

            var encoded = new UTF8Encoding(false).GetBytes(updated);
            var output = hasBom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(encoded).ToArray() : encoded;
            var temp = $"{metadataFilePath}.apply.{Guid.NewGuid():N}.tmp";
            await File.WriteAllBytesAsync(temp, output);
            File.Move(temp, metadataFilePath, true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Logger.LogError("Could not write '{MetadataFilePath}': {Message}", metadataFilePath, ex.Message);
            return false;
        }

        Console.WriteLine($"Applied {modelName}: {declaredVersion} → {minimumVersion} ({metadataFilePath})");
        Logger.LogInformation("Version of '{ModelName}' in '{MetadataFilePath}' changed {Old} -> {New}", modelName,
            metadataFilePath, declaredVersion, minimumVersion);
        return true;
    }

    /// <summary>
    ///     AB#4467 remediation scenario: a dependency range that excludes a newer major available in the catalogs is
    ///     reported, never changed. The author updates the range and runs the command again.
    /// </summary>
    private async Task AddUnreconciledMajorsAsync(CkMetaRootDto meta, string modelName, string? catalogName,
        List<string> warnings)
    {
        foreach (var range in meta.Dependencies ?? [])
        {
            var upper = range.ModelVersionRange.MaxVersion;
            if (upper == null)
            {
                continue;
            }

            var above = new CkModelIdVersionRange(range.Name,
                $"[{(range.ModelVersionRange.MaxInclusive ? upper.Value.Bump(CkSemVerLevel.Patch) : upper.Value)},)");
            var newer = catalogName != null
                ? await _catalogService.IsExistingAsync(catalogName, above)
                : await _catalogService.IsExistingAsync(above);
            // Only a newer MAJOR is a remediation case; a newer minor/patch inside the same major line is not.
            if (newer is { Exists: true, ModelId: not null } &&
                newer.ModelId.Version.Major > (range.ModelVersionRange.MinVersion ?? upper.Value).Major)
            {
                warnings.Add(
                    $"not reconciled automatically: range {range.ModelVersionRange} of {range.Name} excludes " +
                    $"{newer.ModelId.FullName}; update the range of '{modelName}' and run again.");
            }
        }
    }

    private async Task WriteChangelogAsync(string rootPath, CkVersion declaredVersion, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges = null, ModelFragments? fragments = null)
    {
        var changelogFilePath = Path.Combine(rootPath, CkChangelogFragments.ChangelogFileName);
        var existingContent = File.Exists(changelogFilePath)
            ? await File.ReadAllTextAsync(changelogFilePath)
            : null;

        var updatedContent = _changelogGenerator.Generate(existingContent, declaredVersion, DateTime.UtcNow,
            requiredLevel, classifiedChanges, note, acknowledgedChanges, fragments?.Fragments);
        await File.WriteAllTextAsync(changelogFilePath, updatedContent);
        Logger.LogInformation("Changelog section for version {Version} written to '{ChangelogFilePath}'",
            declaredVersion, changelogFilePath);

        if (fragments is not { Count: > 0 })
        {
            return;
        }

        // The collected fragments are deleted (exactly those of this model), the directory when it is empty
        foreach (var fragment in fragments.Fragments)
        {
            File.Delete(Path.Combine(fragments.RepositoryRoot, fragment.Path));
            Logger.LogInformation("Changelog fragment '{Fragment}' collected into '{ChangelogFilePath}' and deleted",
                fragment.Path, changelogFilePath);
        }

        var fragmentDirectory = Path.Combine(fragments.RepositoryRoot, CkChangelogFragments.FragmentDirectory);
        if (!Directory.EnumerateFileSystemEntries(fragmentDirectory).Any())
        {
            Directory.Delete(fragmentDirectory);
        }
    }

    /// <summary>
    ///     The changelog fragments whose target is the <c>CHANGELOG.md</c> next to <c>ckModel.yaml</c>, with the
    ///     repository root they were read from. Empty when the model lies in no git repository.
    /// </summary>
    private sealed record ModelFragments(string RepositoryRoot, IReadOnlyList<CkChangelogFragment> Fragments)
    {
        public static readonly ModelFragments None = new("", []);

        public int Count => Fragments.Count;

        public string PathList => string.Join(", ", Fragments.Select(f => f.Path));
    }

    /// <summary>
    ///     Reads every changelog fragment of the repository of <paramref name="rootPath" /> (the nearest directory with a
    ///     <c>.git</c> entry) with the rules of the shared collector and returns those of this model. Adds
    ///     <c>OCTO-CK105</c> to <paramref name="errors" /> for an invalid fragment, a target that does not exist and a
    ///     target that is no CK model changelog (no <c>ckModel.yaml</c> next to it).
    /// </summary>
    private ModelFragments ReadModelFragments(string rootPath, string modelName, List<string> errors)
    {
        var repositoryRoot = CkChangelogFragments.FindRepositoryRoot(rootPath);
        if (repositoryRoot == null)
        {
            return ModelFragments.None;
        }

        IReadOnlyList<CkChangelogFragment> all;
        try
        {
            all = CkChangelogFragments.ReadAll(repositoryRoot);
        }
        catch (CkChangelogFragmentException ex)
        {
            errors.Add($"OCTO-CK105: Changelog fragment refused: {ex.Message} (repository '{repositoryRoot}'). " +
                       "Fix or remove it; the format is that of the shared changelog collector.");
            return ModelFragments.None;
        }

        foreach (var fragment in all.Where(f => f.Target != null))
        {
            var targetDirectory = Path.GetDirectoryName(Path.Combine(repositoryRoot,
                fragment.Target!.Replace('/', Path.DirectorySeparatorChar)))!;
            if (!File.Exists(Path.Combine(targetDirectory, MetadataFileName)))
            {
                errors.Add(
                    $"OCTO-CK105: Changelog fragment '{fragment.Path}' targets '{fragment.Target}', which is no CK model " +
                    $"changelog: there is no {MetadataFileName} next to it. Point the target at the CHANGELOG.md next " +
                    "to the ckModel.yaml of an existing model, or remove the target line for the repository changelog.");
            }
        }

        var target = CkChangelogFragments.ToTarget(repositoryRoot,
            Path.Combine(rootPath, CkChangelogFragments.ChangelogFileName));
        var mine = all.Where(f => f.Target == target).ToList();
        if (mine.Count > 0)
        {
            Logger.LogInformation("{Count} changelog fragment(s) target model '{ModelName}' ({Target})", mine.Count,
                modelName, target);
        }

        return new ModelFragments(repositoryRoot, mine);
    }

    /// <summary>
    ///     For the fragments of this model: with <c>--changelog</c> refuses (<c>OCTO-CK107</c>) a CHANGELOG.md that
    ///     already has a section of the declared version - a second run would replace that section and lose the text
    ///     collected into it before; without the flag reports the waiting fragments (<c>OCTO-CK108</c>, a warning, an
    ///     error with <c>--requireCollectedFragments</c>).
    ///     Without waiting fragments <c>--changelog</c> also refuses (<c>OCTO-CK107</c>) an existing section that holds
    ///     lines the generator does not write (fragments collected by an earlier run, hand-written text).
    /// </summary>
    private async Task AddFragmentFindingsAsync(string rootPath, CkVersion declaredVersion, ModelFragments fragments,
        bool writeChangelog, List<string> errors, List<string> warnings)
    {
        if (!writeChangelog)
        {
            if (fragments.Count > 0)
            {
                // The publishing run (--requireCollectedFragments) refuses: a version published with waiting fragments
                // would turn every later build of it red with OCTO-CK106
                (_requireCollectedFragments ? errors : warnings).Add(
                    $"OCTO-CK108: {fragments.Count} changelog fragment(s) wait for this model ({fragments.PathList}) and " +
                    "are not collected: run ValidateVersion with --changelog, which writes them into the section of " +
                    $"{declaredVersion} and deletes them, before {declaredVersion} is published.");
            }

            return;
        }

        var changelogFilePath = Path.Combine(rootPath, CkChangelogFragments.ChangelogFileName);
        var existingContent = File.Exists(changelogFilePath) ? await File.ReadAllTextAsync(changelogFilePath) : null;
        if (!_changelogGenerator.HasSection(existingContent, declaredVersion))
        {
            return;
        }

        if (fragments.Count > 0)
        {
            errors.Add(
                $"OCTO-CK107: The CHANGELOG.md of this model already has a section for {declaredVersion}, and changelog " +
                $"fragment(s) wait for it ({fragments.PathList}). Fragments are collected only into a new section: " +
                $"remove the section of {declaredVersion} (its generated part is written again) and run --changelog again.");
            return;
        }

        // A second run replaces the section: text collected from fragments by an earlier run (or written by hand)
        // would be lost without a trace, the fragments are already deleted
        var ungenerated = _changelogGenerator.GetUngeneratedLines(existingContent, declaredVersion);
        if (ungenerated.Count > 0)
        {
            errors.Add(
                $"OCTO-CK107: The section for {declaredVersion} in the CHANGELOG.md of this model holds {ungenerated.Count} " +
                $"line(s) the generator does not write (collected changelog fragments or hand-written text, first: " +
                $"'{ungenerated[0]}'); --changelog would replace the section and lose them. Keep the section as it is " +
                "and run without --changelog, or move the text back into a fragment, remove the section and run " +
                "--changelog again.");
        }
    }

    private void WriteReport(StringBuilder markdownReport, string modelName, string rootPath,
        CkBaselineResolution? baselineResult, CkVersion declaredVersion, CkSemVerValidationResult? validationResult,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, List<string> errors, List<string> warnings,
        List<string> notes, CkAcknowledgementResult? acknowledgement = null)
    {
        var acknowledgedLines = acknowledgement == null
            ? []
            : CkAcknowledgementFormatter.GetAcknowledgedLines(acknowledgement);
        var isValid = errors.Count == 0;
        var resultLabel = isValid ? "VALID" : "ERROR";

        // Console report
        Console.WriteLine();
        Console.WriteLine($"SemVer validation: {modelName} ({rootPath})");
        if (baselineResult?.Baseline != null)
        {
            var cacheAge = baselineResult.CacheUpdatedAt == null
                ? "no cache timestamp"
                : $"cache updated {baselineResult.CacheUpdatedAt:u}, age {FormatAge(DateTime.UtcNow - baselineResult.CacheUpdatedAt.Value)}";
            Console.WriteLine($"  Published: {baselineResult.Baseline.Version} ({FormatCatalog(baselineResult)}, {cacheAge})");
        }
        else
        {
            Console.WriteLine("  Published: - (model not published yet)");
        }

        Console.WriteLine($"  Declared:  {declaredVersion}");
        if (validationResult != null)
        {
            Console.WriteLine(validationResult.RequiredLevel == CkSemVerLevel.None
                ? "  Required:  no bump required (no structural changes)"
                : $"  Required:  {CkModelChangeFormatter.GetLevelLabel(validationResult.RequiredLevel)} bump → minimum version {validationResult.MinimumVersion}");
        }

        if (classifiedChanges.Count > 0)
        {
            Console.WriteLine($"  Changes ({classifiedChanges.Count}):");
            foreach (var classifiedChange in classifiedChanges)
            {
                Console.WriteLine($"    {CkModelChangeFormatter.Format(classifiedChange)}");
            }
        }

        // AB#6270: behavioural changes and changes that require an acknowledge, listed once more (only when present).
        var behavioural = classifiedChanges.Where(c => c.IsBehavioural || c.RequiresAcknowledge).ToList();
        if (behavioural.Count > 0)
        {
            Console.WriteLine($"  Behavioural changes ({behavioural.Count}):");
            foreach (var classifiedChange in behavioural)
            {
                Console.WriteLine($"    {CkModelChangeFormatter.Format(classifiedChange)}{AcknowledgeSuffix(classifiedChange)}");
            }
        }

        if (acknowledgedLines.Count > 0)
        {
            Console.WriteLine($"  Acknowledged changes ({acknowledgedLines.Count}):");
            foreach (var line in acknowledgedLines)
            {
                Console.WriteLine($"    {line}");
            }
        }

        foreach (var note in notes)
        {
            Console.WriteLine($"  Note: {note}");
        }

        foreach (var warning in warnings)
        {
            Console.WriteLine($"  Warning: {warning}");
        }

        foreach (var error in errors)
        {
            Console.WriteLine($"  Error: {error}");
        }

        Console.WriteLine($"  Result: {resultLabel}");

        // Markdown report
        markdownReport.Append($"\n## {modelName} — {resultLabel}\n\n");
        if (baselineResult?.Baseline != null)
        {
            markdownReport.Append($"- Published: `{baselineResult.Baseline.Version}` ({FormatCatalog(baselineResult)})\n");
        }
        else
        {
            markdownReport.Append("- Published: — (model not published yet)\n");
        }

        markdownReport.Append($"- Declared: `{declaredVersion}`\n");
        if (validationResult != null)
        {
            markdownReport.Append(validationResult.RequiredLevel == CkSemVerLevel.None
                ? "- Required: no bump required (no structural changes)\n"
                : $"- Required: **{CkModelChangeFormatter.GetLevelLabel(validationResult.RequiredLevel)}** bump → minimum version `{validationResult.MinimumVersion}`\n");
        }

        if (classifiedChanges.Count > 0)
        {
            markdownReport.Append($"\n### Changes ({classifiedChanges.Count})\n\n");
            foreach (var classifiedChange in classifiedChanges)
            {
                markdownReport.Append(
                    $"- **{CkModelChangeFormatter.GetLevelLabel(classifiedChange.Level)}** {CkModelChangeFormatter.Format(classifiedChange.Change)} — {classifiedChange.Reason}\n");
            }
        }

        if (behavioural.Count > 0)
        {
            markdownReport.Append($"\n### Behavioural changes ({behavioural.Count})\n\n");
            foreach (var classifiedChange in behavioural)
            {
                markdownReport.Append(
                    $"- **{CkModelChangeFormatter.GetLevelLabel(classifiedChange.Level)}** {CkModelChangeFormatter.Format(classifiedChange.Change)} — {classifiedChange.Reason}{AcknowledgeSuffix(classifiedChange)}\n");
            }
        }

        if (acknowledgedLines.Count > 0)
        {
            markdownReport.Append($"\n### Acknowledged changes ({acknowledgedLines.Count})\n\n");
            foreach (var line in acknowledgedLines)
            {
                markdownReport.Append($"- {line}\n");
            }
        }

        AppendMarkdownList(markdownReport, "Notes", notes);
        AppendMarkdownList(markdownReport, "Warnings", warnings);
        AppendMarkdownList(markdownReport, "Errors", errors);
    }

    /// <summary>
    ///     Baseline catalog for the report; a local baseline is marked, published ones print as before.
    /// </summary>
    private static string FormatCatalog(CkBaselineResolution baseline) =>
        (baseline.CatalogName ?? "unknown catalog") + (baseline.IsLocal ? ", local build, not a publish" : "");

    /// <summary>
    ///     AB#5450 rule 5: the report says when the baseline comes from the previous major line and which local
    ///     entries were ignored. Nothing is added for the common case (published baseline of the same major).
    /// </summary>
    private static void AddBaselineNotes(CkBaselineResolution baseline, List<string> notes)
    {
        if (baseline.IsFromLowerMajor && baseline.Baseline != null)
        {
            notes.Add(
                $"New major line {baseline.DeclaredVersion.Major}: the baseline is {baseline.Baseline.FullName}, the newest " +
                "version of the previous major line (diff, migration check and changelog run against it).");
        }

        if (baseline.IgnoredLocalEntries.Count > 0)
        {
            notes.Add(
                "Local catalog entries at or above the declared version were ignored as baseline (earlier local builds, " +
                $"not published): {string.Join(", ", baseline.IgnoredLocalEntries.Select(id => id.FullName))}.");
        }
    }

    private static string AcknowledgeSuffix(CkClassifiedModelChange change) =>
        change.RequiresAcknowledge ? " (requires acknowledge)" : "";

    private static void AppendMarkdownList(StringBuilder markdownReport, string heading, List<string> entries)
    {
        if (entries.Count == 0)
        {
            return;
        }

        markdownReport.Append($"\n### {heading}\n\n");
        foreach (var entry in entries)
        {
            markdownReport.Append($"- {entry.Replace(Environment.NewLine, " ")}\n");
        }
    }

    private static string FormatAge(TimeSpan age)
    {
        if (age < TimeSpan.Zero)
        {
            age = TimeSpan.Zero;
        }

        if (age.TotalHours >= 1)
        {
            return $"{(int)age.TotalHours}h {age.Minutes:D2}m";
        }

        return age.TotalMinutes >= 1 ? $"{(int)age.TotalMinutes}m" : $"{(int)age.TotalSeconds}s";
    }
}
