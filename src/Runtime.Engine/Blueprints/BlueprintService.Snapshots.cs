using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>AB#11302: the part of the blueprint service that saves the values an update overwrites.</summary>
internal partial class BlueprintService
{
    /// <summary>FromVersion of a snapshot when no version of the blueprint was in effect.</summary>
    private const string NoPreviousVersion = "none";

    private const string InstallMode = "Install";

    private const string StoreNotWorking = "The backup store of the tenant does not work, see the service log.";

    /// <summary>The option the caller sets to run without a backup, named as the API takes it.</summary>
    private const string AllowWithoutOption = $"Snapshot = {nameof(BlueprintSnapshotMode.AllowWithout)}";

    private const string WithoutSnapshotHint =
        $"Nothing was changed. To run it anyway, repeat it with the option {AllowWithoutOption}; there is then no way back " +
        "except a restore of the whole tenant, so take a tenant dump first.";

    private const string NoWayBack = "No backup, no way back: ";

    /// <summary>The preview of an update together with what the apply needs of it.</summary>
    private sealed class UpdatePlan
    {
        public BlueprintUpdateDiff? Diff { get; set; }

        public BlueprintMetaRootDto? TargetBlueprint { get; set; }

        public BlueprintId? PreviousVersion { get; set; }

        public SnapshotPlan? Snapshot { get; set; }

        public SnapshotLock? Lock { get; set; }
    }

    /// <summary>The reservation of one blueprint; without a token the store did not work.</summary>
    private sealed record SnapshotLock(string BlueprintName, string? Token);

    /// <summary>An operation that stops because of its backup, with the code for the caller.</summary>
    private sealed class SnapshotException(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    /// <summary>A snapshot that is prepared but not saved, or the reason why there is none.</summary>
    private sealed class SnapshotPlan
    {
        public required BlueprintSnapshot Snapshot { get; init; }

        /// <summary>Snapshot of the update before this one, when that one did not finish.</summary>
        public BlueprintSnapshot? Pending { get; init; }

        public string? ErrorCode { get; set; }

        public string? Error { get; set; }

        /// <summary>The mode the operation runs in, for the second save.</summary>
        public BlueprintSnapshotMode Mode { get; set; } = BlueprintSnapshotMode.Required;

        /// <summary>The stored snapshot is incomplete and still has to be replaced by its metadata.</summary>
        public bool SaveAtEnd { get; set; }

        public bool MigratesData => Snapshot.Reversibility.Reasons.Any(r => r.Cause == BlueprintIrreversibleCause.CkMigration);
    }

    private BlueprintSnapshotBuilder SnapshotBuilder => new(_ckCacheService);

    private BlueprintReversibilityJudge ReversibilityJudge => new(_blueprintCatalogManager, _runtimeRepositoryProvider,
        _ckModelUpgradeService, _ckCatalogService, _migrationContentProvider);

    /// <summary>Prepares the snapshot of an update from the diff of its preview. Read-only.</summary>
    private async Task PlanUpdateSnapshotAsync(string tenantId, BlueprintId targetVersion, BlueprintUpdateMode mode,
        BlueprintUpdateOptions options, UpdatePlan plan, BlueprintUpdatePreview preview, CancellationToken cancellationToken)
    {
        if (options.Snapshot == BlueprintSnapshotMode.Off)
        {
            preview.Reversibility = new BlueprintReversibility
            {
                Reasons =
                [
                    BlueprintReversibilityJudge.Reason(BlueprintIrreversibleCause.NoSnapshot, targetVersion.Name,
                        "Backups are switched off for this update, so the values it overwrites are not saved.")
                ]
            };
            preview.Warnings.AddRange(DescribeReversibility(preview.Reversibility, []));
            return;
        }

        try
        {
            // The installation record is the live view; the history misses blueprints installed as a dependency.
            plan.PreviousVersion = (await _installations.GetByBlueprintNameAsync(tenantId, targetVersion.Name, cancellationToken)
                .ConfigureAwait(false))?.BlueprintId ?? plan.PreviousVersion;
            if (_snapshotStore == null || plan.TargetBlueprint == null)
            {
                throw new InvalidOperationException(_snapshotStore == null
                    ? "No store for blueprint backups is registered."
                    : "The preview ended before it read the target version.");
            }

            var repository = await _runtimeRepositoryProvider.GetRepositoryAsync(tenantId, cancellationToken)
                                 .ConfigureAwait(false)
                             ?? throw new InvalidOperationException($"No runtime repository available for tenant {tenantId}");

            var input = new BlueprintSnapshotInput { Imports = [], TargetSource = targetVersion.FullName };
            if (mode != BlueprintUpdateMode.Migration && plan.Diff != null)
            {
                ApplyConflictOverrides(plan.Diff, options.ConflictResolutions ?? [], mode, new BlueprintUpdateResult());
                var imports = SelectImports(plan.Diff, mode);
                if (BlueprintStreamDataGate.ContainsStreamData([], imports)
                    && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
                {
                    BlueprintStreamDataGate.RemoveStreamDataEntities(imports, targetVersion);
                }

                input = ToSnapshotInput(plan.Diff, imports, mode, options, targetVersion);
            }

            plan.Snapshot = await PlanSnapshotAsync(repository, plan.PreviousVersion, targetVersion, mode.ToString(), input,
                plan.TargetBlueprint.CkModelDependencies ?? [], cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Could not prepare the snapshot of {BlueprintId} for tenant {TenantId}", targetVersion, tenantId);
            plan.Snapshot = new SnapshotPlan
            {
                Snapshot = NewSnapshot(plan.PreviousVersion, targetVersion, mode.ToString()),
                ErrorCode = BlueprintSnapshotErrorCodes.Failed,
                Error = $"The values the update overwrites were not readable ({e.GetType().Name}, see the service log)."
            };
        }

        if (plan.Lock is { Token: null } && plan.Snapshot.Error == null)
        {
            plan.Snapshot.ErrorCode = BlueprintSnapshotErrorCodes.Failed;
            plan.Snapshot.Error = StoreNotWorking;
        }

        if (plan.Snapshot.Error != null)
        {
            AddNoSnapshotReason(plan.Snapshot);
            if (options.Snapshot == BlueprintSnapshotMode.Required)
            {
                preview.Warnings.Add($"The update will be refused ({plan.Snapshot.ErrorCode}): {plan.Snapshot.Error}");
            }
        }

        preview.Reversibility = plan.Snapshot.Snapshot.Reversibility;
        preview.SnapshotError = plan.Snapshot.Error;
        preview.NotRestorable.AddRange(NotRestorable(plan.Snapshot.Snapshot));
        preview.Warnings.AddRange(DescribeReversibility(preview.Reversibility, preview.NotRestorable));
    }

    /// <summary>
    /// Reserves the blueprint before the operation plans its backup. Throws when another update holds it; when the store
    /// does not work the snapshot mode decides later.
    /// </summary>
    private async Task<SnapshotLock?> LockSnapshotsAsync(string tenantId, string blueprintName, BlueprintSnapshotMode mode,
        CancellationToken cancellationToken)
    {
        if (_snapshotStore == null || mode == BlueprintSnapshotMode.Off)
        {
            return null;
        }

        string? token;
        try
        {
            token = await _snapshotStore.TryLockAsync(tenantId, blueprintName, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Could not reserve blueprint {BlueprintName} of tenant {TenantId}", blueprintName, tenantId);
            return new SnapshotLock(blueprintName, null);
        }

        return token != null
            ? new SnapshotLock(blueprintName, token)
            : throw new SnapshotException(BlueprintSnapshotErrorCodes.Running,
                $"{BlueprintSnapshotErrorCodes.Running}: another update of '{blueprintName}' runs on this tenant. Nothing was " +
                "changed. Repeat it when that one has ended; an update that crashed blocks the next one for at most " +
                $"{Math.Max(1, _snapshotOptions.LockMinutes)} minutes.");
    }

    /// <summary>Right before the seed is written: the reservation may have run out during a long CK migration.</summary>
    private async Task RenewSnapshotLockAsync(string tenantId, SnapshotLock? held, CancellationToken cancellationToken)
    {
        if (held?.Token != null && !await _snapshotStore!
                .RenewLockAsync(tenantId, held.BlueprintName, held.Token, cancellationToken).ConfigureAwait(false))
        {
            throw new SnapshotException(BlueprintSnapshotErrorCodes.Running,
                $"{BlueprintSnapshotErrorCodes.Running}: another update of '{held.BlueprintName}' has started because this one " +
                "took too long. This one wrote no entity of the blueprint; CK models it raised stay installed.");
        }
    }

    private async Task ReleaseSnapshotLockAsync(string tenantId, SnapshotLock? held)
    {
        if (held?.Token == null)
        {
            return;
        }

        try
        {
            await _snapshotStore!.ReleaseLockAsync(tenantId, held.BlueprintName, held.Token, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Could not release blueprint {BlueprintName} of tenant {TenantId}; it is free again after {Minutes} minutes",
                held.BlueprintName, tenantId, _snapshotOptions.LockMinutes);
        }
    }

    private static void AddNoSnapshotReason(SnapshotPlan plan)
    {
        var reasons = plan.Snapshot.Reversibility.Reasons;
        reasons.RemoveAll(r => r.Cause == BlueprintIrreversibleCause.NoSnapshot);
        reasons.Add(BlueprintReversibilityJudge.Reason(BlueprintIrreversibleCause.NoSnapshot, plan.Snapshot.BlueprintName,
            $"The overwritten values are not saved. {plan.Error}"));
    }

    /// <summary>The stable log line of an operation that runs without a backup.</summary>
    private void LogNoWayBack(string tenantId, SnapshotPlan plan) => _logger.LogWarning(
        "No backup, no way back: blueprint {BlueprintName} of tenant {TenantId} changes from {FromVersion} to {ToVersion} without a backup ({ErrorCode})",
        plan.Snapshot.BlueprintName, tenantId, plan.Snapshot.FromVersion, plan.Snapshot.ToVersion, plan.ErrorCode);

    private async Task<SnapshotPlan> PlanSnapshotAsync(IRuntimeRepository repository, BlueprintId? previousVersion,
        BlueprintId targetVersion, string mode, BlueprintSnapshotInput input,
        IReadOnlyCollection<CkModelIdVersionRange> ckDependencies, CancellationToken cancellationToken)
    {
        var tenantId = repository.TenantId;
        var snapshot = NewSnapshot(previousVersion, targetVersion, mode);
        var pending = await FindPendingSnapshotAsync(tenantId, snapshot, cancellationToken).ConfigureAwait(false);
        var capture = await SnapshotBuilder.CaptureAsync(repository, input, pending, cancellationToken).ConfigureAwait(false);
        snapshot.Entities = capture.Entities;

        if (BlueprintStreamDataGate.ContainsStreamData(ckDependencies, [])
            && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            ckDependencies = BlueprintStreamDataGate.WithoutStreamDataModel(ckDependencies);
        }

        var judgement = await ReversibilityJudge.JudgeAsync(tenantId, previousVersion, ckDependencies, cancellationToken)
            .ConfigureAwait(false);
        snapshot.CkModelsBefore = judgement.CkModelsBefore;
        snapshot.CkModelsAfter = judgement.CkModelsAfter;

        var reasons = snapshot.Reversibility.Reasons;
        if (previousVersion == null)
        {
            reasons.Add(BlueprintReversibilityJudge.Reason(BlueprintIrreversibleCause.PreviousVersionUnavailable,
                targetVersion.Name, $"No version of {targetVersion.Name} is installed, so there is no version to go back to."));
        }

        if (mode == nameof(BlueprintUpdateMode.Migration))
        {
            reasons.Add(BlueprintReversibilityJudge.Reason(BlueprintIrreversibleCause.MigrationMode, targetVersion.FullName,
                "Migration mode runs a script of the blueprint; what it changes is not saved."));
        }

        reasons.AddRange(judgement.Reasons);
        reasons.AddRange(capture.ArchiveReasons);

        if (pending != null)
        {
            // What the unfinished update did to the CK models and archives stays true for this one.
            foreach (var (model, version) in pending.CkModelsBefore)
            {
                snapshot.CkModelsBefore[model] = version;
            }

            var unfinished = await ReversibilityJudge.JudgeUnfinishedAsync(tenantId, pending.CkModelsBefore, cancellationToken)
                .ConfigureAwait(false);
            foreach (var old in unfinished.Concat(pending.Reversibility.Reasons)
                         .Where(old => reasons.All(r => r.Cause != old.Cause || r.Subject != old.Subject)))
            {
                reasons.Add(old);
            }
        }

        var plan = new SnapshotPlan { Snapshot = snapshot, Pending = pending };
        try
        {
            _snapshotStore!.EnsureStorable(snapshot);
        }
        catch (BlueprintSnapshotTooLargeException e)
        {
            reasons.Add(BlueprintReversibilityJudge.Reason(BlueprintIrreversibleCause.SnapshotTooLarge,
                targetVersion.FullName, $"Not reversible, backup too large: {e.Message}"));
            plan.ErrorCode = BlueprintSnapshotErrorCodes.TooLarge;
            plan.Error = e.Message;
        }

        return plan;
    }

    private static BlueprintSnapshot NewSnapshot(BlueprintId? previousVersion, BlueprintId targetVersion, string mode) => new()
    {
        BlueprintName = targetVersion.Name,
        FromVersion = previousVersion?.Version.ToString() ?? NoPreviousVersion,
        ToVersion = targetVersion.Version.ToString() ?? string.Empty,
        Mode = mode,
        CreatedAt = DateTime.UtcNow
    };

    /// <summary>The newest snapshot, when its update started from the version still in effect and did not finish.</summary>
    private async Task<BlueprintSnapshot?> FindPendingSnapshotAsync(string tenantId, BlueprintSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var newest = (await _snapshotStore!.ListAsync(tenantId, snapshot.BlueprintName, cancellationToken)
            .ConfigureAwait(false)).FirstOrDefault();
        return newest is { State: BlueprintSnapshotState.Pending } && newest.FromVersion == snapshot.FromVersion
            ? await _snapshotStore.GetAsync(tenantId, newest.Id, cancellationToken).ConfigureAwait(false)
            : null;
    }

    /// <summary>
    /// Saves a prepared snapshot before the first change. Returns the error that stops the operation, or null; without a
    /// snapshot (the caller accepts that) the reason is added to the verdict.
    /// </summary>
    private async Task<(string Code, string Message)?> SaveSnapshotAsync(string tenantId, SnapshotPlan plan,
        BlueprintSnapshotMode mode, CancellationToken cancellationToken)
    {
        plan.Mode = mode;
        if (plan.Error == null)
        {
            try
            {
                await _snapshotStore!.SaveAsync(tenantId, plan.Snapshot, cancellationToken).ConfigureAwait(false);
                return null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "Could not save the snapshot of {BlueprintName} for tenant {TenantId}",
                    plan.Snapshot.BlueprintName, tenantId);
                plan.ErrorCode = BlueprintSnapshotErrorCodes.Failed;
                plan.Error = $"The backup could not be saved ({e.GetType().Name}, see the service log).";
            }
        }

        AddNoSnapshotReason(plan);
        if (mode == BlueprintSnapshotMode.AllowWithout)
        {
            LogNoWayBack(tenantId, plan);
            return null;
        }

        return (plan.ErrorCode!,
            $"{plan.ErrorCode}: the backup of the values that '{plan.Snapshot.BlueprintName}-{plan.Snapshot.ToVersion}' " +
            $"overwrites could not be saved: {plan.Error} {WithoutSnapshotHint}");
    }

    /// <summary>
    /// Right before the seed is written: completes the snapshot with the types and attributes the CK models of this
    /// operation brought and with edits made since it was taken. When that fails the operation stops; one that may run
    /// without a backup drops the incomplete one and goes on.
    /// </summary>
    private Task CompleteSnapshotAsync(IRuntimeRepository repository, SnapshotPlan? plan, BlueprintSnapshotInput input,
        CancellationToken cancellationToken) =>
        ChangeSavedSnapshotAsync(repository.TenantId, plan, p => CompleteSnapshotCoreAsync(repository, p, input, cancellationToken),
            cancellationToken);

    /// <summary>
    /// After the CK models are installed and migrated: corrects the versions and the verdict of a saved snapshot. A service
    /// installs its own version of a CK model, which can be higher than the lowest one the blueprint accepts.
    /// </summary>
    private Task CorrectSnapshotVerdictAsync(string tenantId, SnapshotPlan? plan, CancellationToken cancellationToken) =>
        ChangeSavedSnapshotAsync(tenantId, plan, async p =>
        {
            var snapshot = p.Snapshot;
            var corrected = await ReversibilityJudge.JudgeInstalledAsync(tenantId,
                snapshot.FromVersion == NoPreviousVersion ? null : new BlueprintId(snapshot.BlueprintName, snapshot.FromVersion),
                snapshot.CkModelsBefore, snapshot.CkModelsAfter, cancellationToken).ConfigureAwait(false);
            if (corrected == null)
            {
                return;
            }

            var reasons = snapshot.Reversibility.Reasons;
            reasons.RemoveAll(r => corrected.Any(n => n.Cause == r.Cause && n.Subject == r.Subject));
            reasons.AddRange(corrected);
            await _snapshotStore!.SaveAsync(tenantId, snapshot, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Runs a change of a saved snapshot; a failure stops the operation or drops the snapshot, as its mode says.</summary>
    private async Task ChangeSavedSnapshotAsync(string tenantId, SnapshotPlan? plan, Func<SnapshotPlan, Task> change,
        CancellationToken cancellationToken)
    {
        // With an error the snapshot was dropped already.
        if (plan == null || plan.Snapshot.Id.Length == 0 || plan.Error != null)
        {
            return;
        }

        try
        {
            await change(plan).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogError(e, "Could not complete the snapshot of {BlueprintName} for tenant {TenantId}",
                plan.Snapshot.BlueprintName, tenantId);
            (plan.ErrorCode, plan.Error) = e is BlueprintSnapshotTooLargeException
                ? (BlueprintSnapshotErrorCodes.TooLarge, e.Message)
                : (BlueprintSnapshotErrorCodes.Failed,
                    $"The backup could not be completed ({e.GetType().Name}, see the service log).");
            AddNoSnapshotReason(plan);
            if (plan.Mode != BlueprintSnapshotMode.AllowWithout)
            {
                throw new SnapshotException(plan.ErrorCode, $"{plan.ErrorCode}: {plan.Error} No entity of the blueprint was " +
                    $"written; CK models this operation raised stay installed. Repeat it, or run it with the option " +
                    $"{AllowWithoutOption}; there is then no way back except a restore of the whole tenant.");
            }

            // An incomplete backup must not look like a way back: only its metadata and the verdict stay.
            LogNoWayBack(tenantId, plan);
            plan.Snapshot.Entities = [];
            try
            {
                await _snapshotStore!.SaveAsync(tenantId, plan.Snapshot, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception again) when (again is not OperationCanceledException)
            {
                _logger.LogError(again, "Could not replace the incomplete snapshot {SnapshotId} of tenant {TenantId}; it is tried again at the end",
                    plan.Snapshot.Id, tenantId);
                plan.SaveAtEnd = true;
            }
        }
    }

    private async Task CompleteSnapshotCoreAsync(IRuntimeRepository repository, SnapshotPlan plan, BlueprintSnapshotInput input,
        CancellationToken cancellationToken)
    {
        var capture = await SnapshotBuilder.CaptureAsync(repository, input, plan.Pending, cancellationToken)
            .ConfigureAwait(false);
        var changed = BlueprintSnapshotBuilder.Merge(plan.Snapshot.Entities, capture.Entities, !plan.MigratesData);
        changed |= SnapshotBuilder.DropUnprotectedSecrets(repository.TenantId, plan.Snapshot.Entities);
        foreach (var reason in capture.ArchiveReasons.Where(n => plan.Snapshot.Reversibility.Reasons
                     .All(r => r.Cause != n.Cause || r.Subject != n.Subject)).ToList())
        {
            plan.Snapshot.Reversibility.Reasons.Add(reason);
            changed = true;
        }

        if (changed)
        {
            await _snapshotStore!.SaveAsync(repository.TenantId, plan.Snapshot, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>After a successful operation: marks the snapshot and deletes the old ones. Failures are warnings.</summary>
    private async Task FinishSnapshotAsync(string tenantId, SnapshotPlan? plan, Action<string> warn,
        CancellationToken cancellationToken)
    {
        if (plan == null || plan.Snapshot.Id.Length == 0)
        {
            return;
        }

        try
        {
            if (plan.SaveAtEnd)
            {
                await _snapshotStore!.SaveAsync(tenantId, plan.Snapshot, cancellationToken).ConfigureAwait(false);
                plan.SaveAtEnd = false;
            }

            await _snapshotStore!.MarkCompletedAsync(tenantId, plan.Snapshot.Id, cancellationToken).ConfigureAwait(false);
            await _snapshotStore.PruneAsync(tenantId, plan.Snapshot.BlueprintName,
                Math.Max(1, _snapshotOptions.KeepPerBlueprint), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not finish snapshot {SnapshotId} of tenant {TenantId}", plan.Snapshot.Id, tenantId);
            warn(plan.SaveAtEnd
                ? $"The stored backup '{plan.Snapshot.Id}' is incomplete and could not be replaced; do not use it."
                : $"The backup '{plan.Snapshot.Id}' is saved, but it could not be marked as completed or old backups could " +
                  $"not be deleted: {e.Message}");
        }
    }

    /// <summary>
    /// The last attempt to replace an incomplete snapshot, also after a failed operation: the next one would take it over
    /// and call itself reversible.
    /// </summary>
    private async Task ReplaceIncompleteSnapshotAsync(string tenantId, SnapshotPlan? plan)
    {
        if (plan is not { SaveAtEnd: true })
        {
            return;
        }

        try
        {
            await _snapshotStore!.SaveAsync(tenantId, plan.Snapshot, CancellationToken.None).ConfigureAwait(false);
            plan.SaveAtEnd = false;
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The snapshot {SnapshotId} of tenant {TenantId} is incomplete and could not be replaced; do not use it",
                plan.Snapshot.Id, tenantId);
        }
    }

    private async Task RemoveSnapshotsAsync(string tenantId, string blueprintName, List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (_snapshotStore == null)
        {
            return;
        }

        try
        {
            await _snapshotStore.PruneAsync(tenantId, blueprintName, 0, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not delete the snapshots of {BlueprintName} in tenant {TenantId}", blueprintName, tenantId);
            warnings.Add($"The backups of '{blueprintName}' could not be deleted: {e.Message}");
        }
    }

    /// <summary>
    /// Saves a snapshot for every installed blueprint an install changes, before anything is written. Returns the plans by
    /// blueprint name; an error is added to <paramref name="operationResult" />.
    /// </summary>
    private async Task<Dictionary<string, SnapshotPlan>> SaveInstallSnapshotsAsync(string tenantId, BlueprintId rootId,
        BlueprintApplyOptions options, BlueprintResolutionResult resolution, Dictionary<string, BlueprintId> keptDependencies,
        IReadOnlyDictionary<string, string> variables, IReadOnlyCollection<CkModelIdVersionRange> ckDependencies,
        OperationResult operationResult, List<SnapshotLock> locks, CancellationToken cancellationToken)
    {
        var plans = new Dictionary<string, SnapshotPlan>(StringComparer.Ordinal);
        if (_snapshotStore == null || options.Snapshot == BlueprintSnapshotMode.Off)
        {
            return plans;
        }

        var repository = await _runtimeRepositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, SnapshotMessageNumber,
                $"{BlueprintSnapshotErrorCodes.Failed}: no runtime repository available for tenant {tenantId}. Nothing was changed."));
            return plans;
        }

        var seeds = await SelectSeedsToImportAsync(tenantId, rootId, options.Force, resolution.InstallOrder, keptDependencies,
            cancellationToken).ConfigureAwait(false);
        foreach (var (blueprint, _) in seeds)
        {
            SnapshotLock held;
            try
            {
                held = (await LockSnapshotsAsync(tenantId, blueprint.BlueprintId.Name, options.Snapshot, cancellationToken)
                    .ConfigureAwait(false))!;
            }
            catch (SnapshotException e)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, SnapshotMessageNumber, e.Message));
                return plans;
            }

            locks.Add(held);
            var installed = await _installations.GetByBlueprintNameAsync(tenantId, blueprint.BlueprintId.Name, cancellationToken)
                .ConfigureAwait(false);
            if (installed == null)
            {
                continue;
            }

            SnapshotPlan plan;
            try
            {
                var input = new BlueprintSnapshotInput { Imports = [], TargetSource = blueprint.BlueprintId.FullName };
                var paths = BlueprintSeedData.ResolvePaths(blueprint);
                // Findings of the seed are reported by the import itself.
                var ignored = new OperationResult();
                var seed = paths.Count == 0
                    ? null
                    : await LoadAndTagSeedAsync(blueprint.BlueprintId, paths, variables, ignored, loadedFiles: null,
                        cancellationToken).ConfigureAwait(false);
                if (seed != null)
                {
                    if (BlueprintStreamDataGate.ContainsStreamData(seed.Dependencies, seed.Entities)
                        && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
                    {
                        BlueprintStreamDataGate.RemoveStreamDataEntities(seed.Entities, blueprint.BlueprintId);
                    }

                    var stamps = await ExcludeTenantOwnedFromSeedAsync(tenantId, repository, seed, blueprint.BlueprintId,
                        installed.BlueprintId, variables, ignored, cancellationToken).ConfigureAwait(false);
                    input = ToSnapshotInput(seed.Entities, stamps, blueprint.BlueprintId);
                }

                plan = await PlanSnapshotAsync(repository, installed.BlueprintId, blueprint.BlueprintId, InstallMode, input,
                    ckDependencies, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                _logger.LogError(e, "Could not prepare the snapshot of {BlueprintId} for tenant {TenantId}",
                    blueprint.BlueprintId, tenantId);
                plan = new SnapshotPlan
                {
                    Snapshot = NewSnapshot(installed.BlueprintId, blueprint.BlueprintId, InstallMode),
                    ErrorCode = BlueprintSnapshotErrorCodes.Failed,
                    Error = $"The values the install overwrites were not readable ({e.GetType().Name}, see the service log)."
                };
            }

            if (held.Token == null && plan.Error == null)
            {
                plan.ErrorCode = BlueprintSnapshotErrorCodes.Failed;
                plan.Error = StoreNotWorking;
            }

            if (await SaveSnapshotAsync(tenantId, plan, options.Snapshot, cancellationToken).ConfigureAwait(false) is { } error)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, SnapshotMessageNumber, error.Message));
                return plans;
            }

            plans[blueprint.BlueprintId.Name] = plan;
        }

        return plans;
    }

    /// <summary>Message number of an install stopped because its backup could not be saved.</summary>
    private const int SnapshotMessageNumber = 77;

    /// <summary>Message number of the statement that an install cannot be undone.</summary>
    private const int NotReversibleMessageNumber = 78;

    private static BlueprintSnapshotInput ToSnapshotInput(IReadOnlyList<RtEntityTcDto> imports,
        IEnumerable<(RtCkId<CkTypeId> CkTypeId, RtEntity Entity)> stamps, BlueprintId target) => new()
    {
        Imports = imports,
        Stamps = stamps.Select(s => (s.CkTypeId, s.Entity.RtId)).ToList(),
        TargetSource = target.FullName
    };

    private static BlueprintSnapshotInput ToSnapshotInput(BlueprintUpdateDiff diff, IReadOnlyList<RtEntityTcDto> imports,
        BlueprintUpdateMode mode, BlueprintUpdateOptions options, BlueprintId target) => new()
    {
        Imports = imports,
        Stamps = diff.TenantOwnedStamps.Select(s => (s.CkTypeId, s.Entity.RtId)).ToList(),
        Deletions = SelectDeletions(diff, mode).Select(d => (d.CkTypeId, d.RtId)).ToList(),
        TargetSource = target.FullName,
        IsBlankingConfirmed = (rtId, attribute) => options.AllowBlanking ||
            (options.ConfirmedBlankings?.Any(c => c.RtId == rtId.ToString() &&
                string.Equals(c.AttributeName, attribute, StringComparison.OrdinalIgnoreCase)) ?? false)
    };

    /// <summary>Safe adds only, Merge and Full also update; promoted conflicts apply in every mode.</summary>
    private static List<RtEntityTcDto> SelectImports(BlueprintUpdateDiff diff, BlueprintUpdateMode mode)
    {
        var imports = new List<RtEntityTcDto>(diff.EntitiesToAdd);
        if (mode != BlueprintUpdateMode.Safe)
        {
            imports.AddRange(diff.EntitiesToUpdate);
        }

        imports.AddRange(diff.PromotedConflictUpserts);
        return imports;
    }

    /// <summary>Full deletes orphans; promoted DeleteModified conflicts are deleted as well.</summary>
    private static List<DeletionTarget> SelectDeletions(BlueprintUpdateDiff diff, BlueprintUpdateMode mode)
    {
        var deletions = new List<DeletionTarget>();
        if (mode == BlueprintUpdateMode.Full)
        {
            deletions.AddRange(diff.EntitiesToDelete);
        }

        deletions.AddRange(diff.PromotedConflictDeletions);
        return deletions;
    }

    private static IEnumerable<BlueprintNotRestorableAttribute> NotRestorable(BlueprintSnapshot snapshot) =>
        snapshot.Entities.SelectMany(e => e.Attributes.Where(a => a is { IsOmitted: true, HadValue: true })
            .Select(a => new BlueprintNotRestorableAttribute
            {
                EntityId = e.RtId, CkTypeId = e.CkTypeId, EntityWellKnownName = e.WellKnownName, AttributeName = a.Name
            }));

    private static IEnumerable<string> DescribeReversibility(BlueprintReversibility? reversibility,
        IReadOnlyCollection<BlueprintNotRestorableAttribute> notRestorable)
    {
        foreach (var reason in reversibility?.Reasons ?? [])
        {
            yield return reason.Cause == BlueprintIrreversibleCause.NoSnapshot
                ? $"{NoWayBack}{reason.Message}"
                : $"This update cannot be undone ({reason.Cause}): {reason.Message}";
        }

        if (notRestorable.Count > 0)
        {
            yield return $"{notRestorable.Count} value(s) cannot be restored (secrets stored as plain text, files of deleted entities): " +
                         string.Join(", ", notRestorable.Select(a =>
                             $"{a.CkTypeId}@{a.EntityWellKnownName ?? a.EntityId}/{a.AttributeName}"));
        }
    }
}
