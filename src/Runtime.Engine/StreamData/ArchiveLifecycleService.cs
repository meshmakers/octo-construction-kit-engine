using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Formulas;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.StreamData;

/// <summary>
/// Default <see cref="IArchiveLifecycleService"/> implementation. Pure orchestration of the
/// CkArchive state machine on top of <see cref="IArchiveRuntimeStore"/>,
/// <see cref="IStreamDataRepository"/>, and <see cref="IArchiveAuditTrail"/>; no DB-specific code
/// lives here.
/// </summary>
/// <remarks>
/// Operation ordering follows concept §11: when both the data store (CrateDB) and the entity store
/// (MongoDB) are touched, Crate is updated first and the entity store last. Because the Crate
/// operations are idempotent (<c>EnsureArchiveCreatedAsync</c> uses <c>CREATE TABLE IF NOT EXISTS</c>
/// and <c>DeleteArchiveAsync</c> uses <c>DROP TABLE IF EXISTS</c>) a retry after a transient
/// failure on the entity-store update converges cleanly without leaving partial state visible to
/// callers (the status-first check keeps inserts and queries gated regardless).
/// </remarks>
/// <summary>
/// Default implementation of <see cref="IArchiveLifecycleService"/>. Public so per-tenant hosts
/// (e.g. the MongoDB tenant context) can construct it directly with tenant-scoped dependencies
/// without going through DI registration.
/// </summary>
public sealed partial class ArchiveLifecycleService : IArchiveLifecycleService
{
    private readonly string _tenantId;
    private readonly IArchiveRuntimeStore _store;
    private readonly IStreamDataRepository _repository;
    private readonly IArchiveAuditTrail _audit;
    private readonly IRollupArchiveRuntimeStore? _rollupStore;
    private readonly IArchiveRecomputeStateStore? _recomputeStateStore;
    private readonly IRecomputeJobStore? _recomputeJobStore;
    private readonly ILogger<ArchiveLifecycleService> _logger;
    private readonly Func<DateTime> _clock;
    private readonly IArchiveCoverageInvalidator? _coverageInvalidator;
    private readonly ICkCacheService? _ckCacheService;
    private readonly ComputedColumnBackfillRunner _backfillRunner;

    /// <summary>Upper bound of a stored <c>Archive.StatusReason</c> (AB#6247), as for the rollup failure reason.</summary>
    private const int MaxStatusReasonLength = 2000;

    /// <summary>
    /// Constructs the lifecycle service. The store and stream-data repository must be
    /// tenant-scoped; the audit trail can be either tenant-scoped or shared (the tenant id is
    /// passed explicitly into every audit call). <paramref name="rollupStore"/> is optional;
    /// when supplied, <see cref="DeleteAsync"/> rejects deletion of source archives that still
    /// have active rollups attached (rollup-archives concept §6, §10) and rollup archives get
    /// their <see cref="RollupArchiveSnapshot.LastAggregatedBucketEnd"/> initialised on the
    /// first activation (rollup-archives concept §4). <paramref name="coverageInvalidator"/> is
    /// optional (AB#5157); when supplied, <see cref="DeleteAsync"/> drops the archive's memoised
    /// coverage so the next coverage query re-measures instead of waiting out the cache TTL.
    /// </summary>
    public ArchiveLifecycleService(
        string tenantId,
        IArchiveRuntimeStore store,
        IStreamDataRepository repository,
        IArchiveAuditTrail audit,
        ILogger<ArchiveLifecycleService> logger,
        IRollupArchiveRuntimeStore? rollupStore = null,
        IArchiveRecomputeStateStore? recomputeStateStore = null,
        IRecomputeJobStore? recomputeJobStore = null,
        Func<DateTime>? clock = null,
        IArchiveCoverageInvalidator? coverageInvalidator = null,
        ICkCacheService? ckCacheService = null)
    {
        _tenantId = tenantId;
        _store = store;
        _repository = repository;
        _audit = audit;
        _rollupStore = rollupStore;
        _recomputeStateStore = recomputeStateStore;
        _recomputeJobStore = recomputeJobStore;
        _logger = logger;
        _clock = clock ?? (() => DateTime.UtcNow);
        _coverageInvalidator = coverageInvalidator;
        _ckCacheService = ckCacheService;
        _backfillRunner = new ComputedColumnBackfillRunner(store, repository, recomputeJobStore, logger, _clock);
    }

    /// <inheritdoc />
    public async Task ActivateAsync(OctoObjectId archiveRtId)
    {
        var snapshot = await LoadAsync(archiveRtId);
        // F1.2-S2 (review M12): checked on every activation, also the re-provisioning of an active archive,
        // so a column added to the definition later cannot reach a Hidden attribute either.
        EnsureNoHiddenColumns(snapshot);

        switch (snapshot.Status)
        {
            case CkArchiveStatus.Activated:
                // Nothing to transition — but the archive DEFINITION may have gained a column since
                // the table was provisioned, and provisioning is the only place that reconciles the
                // two. Returning here left the declaration and the physical table permanently
                // disagreeing: everything written to the new column is dropped as unknown, or, once
                // something references it in SQL, every write to the archive fails. The only way to
                // adopt such a change was to drop the table, which for a populated archive means
                // losing its history. Provisioning is idempotent by contract (CREATE TABLE IF NOT
                // EXISTS plus an add-only column reconciliation), so running it costs one
                // information_schema query when there is nothing to do. A failure here surfaces
                // to the caller but leaves the archive Activated (see EnsureCrateProvisionedAsync).
                await EnsureCrateProvisionedAsync(snapshot);
                return;
            case CkArchiveStatus.Created:
            case CkArchiveStatus.Disabled:
            case CkArchiveStatus.Failed:
                break;
            default:
                throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status, "activate");
        }

        await ValidateRollupForActivationAsync(archiveRtId);
        await EnsureCrateProvisionedAsync(snapshot);
        await EnsureRollupWatermarkInitialisedAsync(archiveRtId);
        await EnsureRollupColumnsPersistedAsync(archiveRtId);
        await TransitionAsync(snapshot, CkArchiveStatus.Activated);
    }

    /// <summary>
    ///     CK v2 (F1.2-S2, review M12): refuses an archive whose ingested column paths reach an attribute with
    ///     <c>access: Hidden</c> (segments matched case-insensitively, array projections <c>[*]</c> ignored).
    ///     Stream-data queries have no access guard. Rollup columns are derived from source archives, which are
    ///     checked themselves. Without a CK cache (optional constructor argument) the check is skipped.
    /// </summary>
    private void EnsureNoHiddenColumns(ArchiveSnapshot snapshot)
    {
        if (_ckCacheService == null)
        {
            return;
        }

        if (ArchiveHiddenColumnGuard.FindHiddenColumn(_ckCacheService, _tenantId, snapshot) is { } hidden)
        {
            throw new HiddenAttributeInArchiveException(snapshot.RtId, snapshot.TargetCkTypeId, hidden.Path,
                hidden.Attribute);
        }
    }

    /// <inheritdoc />
    public async Task<bool> RevalidateAccessAsync(OctoObjectId archiveRtId)
    {
        if (_ckCacheService == null)
        {
            return true;
        }

        var snapshot = await LoadAsync(archiveRtId);
        var hidden = ArchiveHiddenColumnGuard.FindHiddenColumns(_ckCacheService, _tenantId, snapshot);
        if (hidden.Count == 0)
        {
            return true;
        }

        // Rollups are not readable without their aggregations; they record no Hidden columns and stay unreadable.
        var paths = snapshot.RollupAggregations is null ? hidden.Select(h => h.Path).ToList() : [];
        var reason = Truncate(DescribeHiddenColumns(hidden));
        _logger.LogWarning(
            "Archive {ArchiveRtId} captures columns that now reach Hidden attributes ({Columns}); the archive is set to " +
            "Failed and stops ingesting, its history stays queryable without these columns", archiveRtId, reason);
        if (snapshot.Status == CkArchiveStatus.Activated)
        {
            await TransitionAsync(snapshot, CkArchiveStatus.Failed, reason, paths);
        }
        else if (snapshot.IsFailedOnHiddenColumns &&
                 !paths.SequenceEqual(snapshot.HiddenColumns, StringComparer.OrdinalIgnoreCase))
        {
            // AB#6247: a later model change made more (or other) columns Hidden; keep the recorded set current so the
            // query paths hide all of them and the redaction drops all of them. No status change, no transition event.
            await _store.SetStatusAsync(archiveRtId, CkArchiveStatus.Failed, reason, paths);
        }

        return false;
    }

    /// <inheritdoc />
    public Task<ArchiveRedactionResult> RedactHiddenColumnsAsync(OctoObjectId archiveRtId) =>
        RedactAsync(archiveRtId, null);

    /// <inheritdoc />
    public Task<ArchiveRedactionResult> RedactConfirmedHiddenColumnsAsync(OctoObjectId archiveRtId,
        IReadOnlyCollection<string> expectedColumns)
    {
        ArgumentNullException.ThrowIfNull(expectedColumns);
        return RedactAsync(archiveRtId, expectedColumns);
    }

    /// <summary>
    ///     The redaction of <see cref="RedactHiddenColumnsAsync" /> and <see cref="RedactConfirmedHiddenColumnsAsync" />;
    ///     <paramref name="expectedColumns" /> <c>null</c> drops whatever is Hidden at execution time.
    /// </summary>
    private async Task<ArchiveRedactionResult> RedactAsync(OctoObjectId archiveRtId,
        IReadOnlyCollection<string>? expectedColumns)
    {
        if (_ckCacheService == null)
        {
            throw new InvalidOperationException(
                $"Archive {archiveRtId}: the Hidden columns cannot be determined without the CK cache.");
        }

        var snapshot = await LoadAsync(archiveRtId);
        if (snapshot.RollupAggregations is not null)
        {
            // A rollup's columns are derived from its aggregations: change or delete the rollup instead.
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                "redact the Hidden columns of a rollup archive (change or delete the rollup instead)");
        }

        var hidden = ArchiveHiddenColumnGuard.FindHiddenColumns(_ckCacheService, _tenantId, snapshot);
        var paths = hidden.Select(h => h.Path).ToList();

        // The caller's confirmation is checked against exactly the set this call drops, before the state, conflict-key,
        // computed-column and rollup refusals, the audit entry and the drop. A CK model change after this check and before the drop is not serialised with the call (a
        // window of milliseconds, against minutes between the caller's read and the call); that residual race is accepted.
        if (expectedColumns is not null &&
            !new HashSet<string>(expectedColumns, StringComparer.OrdinalIgnoreCase).SetEquals(paths))
        {
            throw new HiddenColumnRedactionColumnsChangedException(archiveRtId,
                expectedColumns.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), paths);
        }

        if (paths.Count > 0)
        {
            if (snapshot.Status == CkArchiveStatus.Activated)
            {
                // Ingest and re-provisioning still work from the definition while the columns are dropped; the access
                // re-validation sets such an archive to Failed, or the operator disables it first.
                throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                    "redact the Hidden columns of an activated archive (disable it first)");
            }

            // A conflict key that names a dropped column would make every write of the resumed archive fail.
            var hiddenPaths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            var keyedPaths = snapshot.ConflictPrecedence
                .Where(k => !k.IsOrigin && hiddenPaths.Contains(k.Column))
                .Select(k => k.Column)
                .ToList();
            if (keyedPaths.Count > 0)
            {
                throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                    $"redact the Hidden columns while ConflictPrecedence still names {string.Join(", ", keyedPaths)} " +
                    "(change the conflict precedence first)");
            }

            // A computed column whose formula - current or pending (a formula change in progress) - reads a dropped
            // column would dangle: refuse before anything is dropped.
            var remaining = snapshot.Columns.Where(c => c.IsComputed || !hiddenPaths.Contains(c.Path)).ToList();
            await _repository.ValidateComputedColumnsAsync(archiveRtId, remaining);
            if (remaining.Any(c => c.HasPendingFormula))
            {
                await _repository.ValidateComputedColumnsAsync(archiveRtId,
                    remaining.Select(c => c.HasPendingFormula ? c with { Formula = c.PendingFormula } : c).ToList());
            }

            // Best-effort: a rollup created between this check and the drop is not seen (rollup creation is not
            // serialised with the redaction).
            var dependents = await FindRollupsAggregatingAsync(archiveRtId, paths);
            if (dependents.Count > 0)
            {
                throw new HiddenColumnRedactionBlockedException(archiveRtId, paths, dependents);
            }

            // Audited before anything is dropped, as the attempt: if the audit were written after the drop and failed, a
            // retry would find no Hidden column any more and the deletion would have no audit entry. A failed attempt is
            // retried with the same definition, so every attempt is recorded.
            var redactedReason =
                Truncate($"RedactHiddenColumns drops the columns {DescribeHiddenColumns(hidden)} and their stored values" +
                         (expectedColumns is null ? string.Empty : " (confirmed by the caller)"));
            await _audit.RecordTransitionAsync(_tenantId, archiveRtId, snapshot.Status, snapshot.Status, redactedReason);
            _logger.LogWarning("Archive {ArchiveRtId}: {Reason}", archiveRtId, redactedReason);

            // Crate first (idempotent DROP COLUMN), entity store last (§11): a failure in between leaves the definition
            // naming columns the table no longer has, which a retry of this call converges.
            await _repository.DropIngestedColumnStorageAsync(snapshot, paths);
            await _store.RemoveIngestedColumnsAsync(archiveRtId, paths);
        }

        var status = snapshot.Status;
        if (snapshot.IsFailedOnHiddenColumns)
        {
            // Resume: the same path as RetryActivation, on the redacted definition.
            var redacted = await LoadAsync(archiveRtId);
            EnsureNoHiddenColumns(redacted);
            await ValidateRollupForActivationAsync(archiveRtId);
            await EnsureCrateProvisionedAsync(redacted);
            await EnsureRollupWatermarkInitialisedAsync(archiveRtId);
            await EnsureRollupColumnsPersistedAsync(archiveRtId);
            await TransitionAsync(redacted, CkArchiveStatus.Activated);
            status = CkArchiveStatus.Activated;
        }

        return new ArchiveRedactionResult(archiveRtId, status, paths);
    }

    /// <summary>
    ///     AB#6247: the rollup archives that aggregate one of <paramref name="paths" /> of the source archive. Dropping such
    ///     a column would break the rollup, so the redaction is refused while one exists.
    /// </summary>
    private async Task<IReadOnlyList<OctoObjectId>> FindRollupsAggregatingAsync(OctoObjectId sourceRtId,
        IReadOnlyCollection<string> paths)
    {
        if (_rollupStore is null)
        {
            return [];
        }

        var wanted = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var dependents = new List<OctoObjectId>();
        await foreach (var archive in _store.EnumerateAsync())
        {
            if (archive.RollupAggregations is null)
            {
                continue;
            }

            var rollup = await _rollupStore.GetAsync(archive.RtId);
            if (rollup is null || !rollup.HasSource(sourceRtId))
            {
                continue;
            }

            if (rollup.Aggregations.Any(a => wanted.Contains(a.SourcePath)))
            {
                dependents.Add(archive.RtId);
            }
        }

        return dependents;
    }

    private static string Truncate(string reason) =>
        reason.Length <= MaxStatusReasonLength ? reason : reason[..MaxStatusReasonLength];

    private static string DescribeHiddenColumns(IEnumerable<(string Path, string Attribute)> hidden) =>
        string.Join(", ", hidden.Select(h => $"'{h.Path}' (reaches the Hidden attribute '{h.Attribute}')"));

    /// <inheritdoc />
    public async Task DisableAsync(OctoObjectId archiveRtId)
    {
        var snapshot = await LoadAsync(archiveRtId);

        if (snapshot.Status == CkArchiveStatus.Disabled) return; // idempotent
        if (snapshot.Status != CkArchiveStatus.Activated)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status, "disable");
        }

        await TransitionAsync(snapshot, CkArchiveStatus.Disabled);

        // AB#4300: the background recompute drain skips non-activated rollups, so any queued backfill /
        // recompute would sit at Pending forever once this archive is disabled. Purge it now so it
        // can't linger as an un-processable ghost job.
        await PurgeRecomputeWorkAsync(archiveRtId, "Archive was disabled — pending recompute cancelled.");
    }

    /// <inheritdoc />
    public Task EnableAsync(OctoObjectId archiveRtId) => ActivateAsync(archiveRtId);

    /// <inheritdoc />
    public async Task RetryActivationAsync(OctoObjectId archiveRtId)
    {
        var snapshot = await LoadAsync(archiveRtId);

        if (snapshot.Status != CkArchiveStatus.Failed)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status, "retry activation of");
        }

        EnsureNoHiddenColumns(snapshot);

        await ValidateRollupForActivationAsync(archiveRtId);
        await EnsureCrateProvisionedAsync(snapshot);
        await EnsureRollupWatermarkInitialisedAsync(archiveRtId);
        await EnsureRollupColumnsPersistedAsync(archiveRtId);
        await TransitionAsync(snapshot, CkArchiveStatus.Activated);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(OctoObjectId archiveRtId)
    {
        var snapshot = await LoadAsync(archiveRtId);

        // Rollup-archives concept §6 / §10: reject source-archive delete while non-soft-deleted
        // rollups still reference it — in either storage form and whatever validity span the
        // reference carries (AB#5157). The guard is skipped silently when no rollup store is
        // registered (deployments without rollups configured), so it costs nothing for the
        // rollup-free path.
        if (_rollupStore is not null)
        {
            var dependentRollups = await _rollupStore.CountActiveRollupsForSourceAsync(archiveRtId);
            if (dependentRollups > 0)
            {
                throw new RollupSourceInUseException(archiveRtId, dependentRollups);
            }
        }

        using var activity = StreamDataDiagnostics.ActivitySource.StartActivity("archive.delete");
        activity?.SetTag("streamdata.archive.rtid", archiveRtId.ToString());
        activity?.SetTag("streamdata.archive.from_status", snapshot.Status.ToString());

        // Crate first (idempotent), entity store last; matches §11.
        await _repository.DeleteArchiveAsync(archiveRtId);
        await _store.ArchiveEntityAsync(archiveRtId);

        // AB#5157: the archive's measured coverage is gone with its table; drop the memo so a
        // coverage query does not keep reporting the deleted range for the rest of the cache TTL.
        _coverageInvalidator?.Invalidate(_tenantId, archiveRtId);

        // AB#4300: drop any queued recompute work so a re-import that reuses this rtId doesn't inherit
        // a stale Pending job + range (the drain would skip the freshly-imported-and-still-Created
        // rollup and the ghost job would sit at Pending until it is activated).
        await PurgeRecomputeWorkAsync(archiveRtId, "Archive was deleted — pending recompute cancelled.");

        await _audit.RecordDeletionAsync(_tenantId, archiveRtId, snapshot.Status);

        StreamDataDiagnostics.Deletions.Add(1,
            new("archive", archiveRtId.ToString()),
            new("from_status", snapshot.Status.ToString()));
    }

    /// <summary>
    /// AB#4300: purge queued recompute work for an archive that is being disabled or deleted so a
    /// leftover Pending job + range can't linger forever. The background drain skips non-activated
    /// rollups, so without this a queued backfill/recompute would sit at Pending with no feedback (and
    /// a delete+re-import that reuses the rtId would inherit it). Clears the pending recompute ranges
    /// and terminates the single active (Pending/Running/Swapping) job as Failed with an explanatory
    /// reason. A no-op for archives with no queued work (raw / time-range, or an idle rollup) and when
    /// the stores are not wired (backward-compatible ctor).
    /// </summary>
    private async Task PurgeRecomputeWorkAsync(OctoObjectId archiveRtId, string reason)
    {
        if (_recomputeStateStore is not null)
        {
            await _recomputeStateStore.ClearPendingRecomputeRangesAsync(archiveRtId);
        }

        if (_recomputeJobStore is null)
        {
            return;
        }

        // AB#8002: queued computed-column backfills of the archive end too. The columns keep their
        // queued state, so re-activating the archive queues them again with a fresh job.
        var now = _clock();
        var jobs = await _recomputeJobStore.GetForArchiveAsync(archiveRtId, 200);
        foreach (var backfill in jobs.Where(j => j.IsComputedColumnBackfill && j.IsActive))
        {
            await _recomputeJobStore.UpdateAsync(backfill with
            {
                State = RecomputeJobState.Failed,
                FinishedAt = now,
                DurationMs = backfill.StartedAt is { } backfillStart ? (int)(now - backfillStart).TotalMilliseconds : 0,
                ErrorReason = reason,
            });
        }

        var active = await _recomputeJobStore.GetActiveForArchiveAsync(archiveRtId);
        if (active is null || active.IsComputedColumnBackfill)
        {
            return;
        }

        await _recomputeJobStore.UpdateAsync(active with
        {
            State = RecomputeJobState.Failed,
            FinishedAt = now,
            DurationMs = active.StartedAt is { } startedAt
                ? (int)(now - startedAt).TotalMilliseconds
                : 0,
            ErrorReason = reason,
        });

        _logger.LogInformation(
            "Cancelled active recompute job {JobId} for archive {ArchiveRtId}: {Reason}",
            active.RtId, archiveRtId, reason);
    }

    /// <inheritdoc />
    public async Task AddComputedColumnAsync(
        OctoObjectId archiveRtId, string name, string formula, FormulaResultType resultType, bool indexed)
    {
        // Inline variant (tests, fixtures, seeds): prepare like the queued add, then run the backfill in
        // this call. The job is created Running so the background drain leaves the column alone.
        var job = await PrepareAddComputedColumnAsync(
            archiveRtId, name, formula, resultType, indexed, RecomputeJobState.Running, CancellationToken.None);
        await _backfillRunner.RunAsync(archiveRtId, name, job, rethrowFailure: true, CancellationToken.None);
    }

    /// <inheritdoc />
    public Task<RecomputeJobSnapshot?> EnqueueAddComputedColumnAsync(
        OctoObjectId archiveRtId, string name, string formula, FormulaResultType resultType, bool indexed,
        CancellationToken cancellationToken = default) =>
        PrepareAddComputedColumnAsync(
            archiveRtId, name, formula, resultType, indexed, RecomputeJobState.Pending, cancellationToken);

    /// <summary>
    /// Validates the new column, persists it <c>Pending</c>, adds the physical column, creates the
    /// backfill job and only then sets the column <c>Backfilling</c> — the state the drain looks for —
    /// so the drain always finds the job the caller was handed (AB#8002). Validation and DDL errors are
    /// thrown; a DDL failure leaves the column <c>Failed</c>.
    /// </summary>
    private async Task<RecomputeJobSnapshot?> PrepareAddComputedColumnAsync(
        OctoObjectId archiveRtId, string name, string formula, FormulaResultType resultType, bool indexed,
        RecomputeJobState jobState, CancellationToken cancellationToken)
    {
        var snapshot = await LoadAsync(archiveRtId);
        if (snapshot.Status != CkArchiveStatus.Activated)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status, "add a computed column to");
        }

        // The caller may write the formula in the archive's logical column vocabulary (Amount.Value),
        // which is what the Studio lists; the evaluator binds the physical form (amountvalue). Rewrite
        // first, so everything from validation onwards deals with the physical form only (AB#4779).
        var physicalFormula = await _repository.NormalizeComputedFormulaAsync(
            archiveRtId, snapshot.Columns, formula, cancellationToken);

        var newColumn = new CkArchiveColumnSpec(string.Empty, indexed, Required: false)
        {
            Name = name,
            Formula = physicalFormula,
            ResultType = resultType,
            ComputedState = ComputedColumnState.Pending,
            ComputedVersion = 0,
        };

        // Validate the prospective full set (existing + new) before any persistence or DDL.
        var prospective = snapshot.Columns.Append(newColumn).ToList();
        await _repository.ValidateComputedColumnsAsync(archiveRtId, prospective, cancellationToken);

        using var activity = StreamDataDiagnostics.ActivitySource.StartActivity("archive.addComputedColumn");
        activity?.SetTag("streamdata.archive.rtid", archiveRtId.ToString());
        activity?.SetTag("streamdata.computedcolumn.name", name);

        // Persist Pending, add the physical column, then hand over to the backfill job, which flips the
        // column to Active — that single state write is the atomic switch (§8).
        await _store.AddComputedColumnAsync(archiveRtId, newColumn);
        var withColumn = await LoadAsync(archiveRtId);

        try
        {
            await _repository.AddComputedColumnStorageAsync(withColumn, name, cancellationToken);
        }
        catch (Exception ex)
        {
            await _store.SetComputedColumnStateAsync(archiveRtId, name, ComputedColumnState.Failed);
            _logger.LogError(ex,
                "Adding the physical column of computed column '{Column}' on archive {Archive} failed; column marked Failed.",
                name, archiveRtId);
            throw;
        }

        var job = await _backfillRunner.CreateJobAsync(archiveRtId, name, jobState, RecomputeTrigger.Manual);
        try
        {
            await _store.SetComputedColumnStateAsync(archiveRtId, name, ComputedColumnState.Backfilling);
        }
        catch (Exception ex)
        {
            await _backfillRunner.FailUnstartedJobAsync(job, $"Queuing the backfill failed: {ex.Message}");
            throw;
        }

        _logger.LogInformation(
            "Computed column '{Column}' added to archive {Archive}; backfill queued as job {JobId}.",
            name, archiveRtId, job?.RtId);
        return job;
    }

    /// <inheritdoc />
    public async Task RemoveComputedColumnAsync(OctoObjectId archiveRtId, string name)
    {
        var snapshot = await LoadAsync(archiveRtId);

        var target = snapshot.Columns.FirstOrDefault(
            c => c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal));
        if (target is null)
        {
            return; // idempotent: already gone (or never a computed column)
        }

        // Validate the post-removal set so a now-dangling reference from another computed column is
        // rejected before we mutate anything (concept §9 / §14).
        var remaining = snapshot.Columns
            .Where(c => !(c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal)))
            .ToList();
        await _repository.ValidateComputedColumnsAsync(archiveRtId, remaining);

        await _store.RemoveComputedColumnAsync(archiveRtId, name);
        _logger.LogInformation("Computed column '{Column}' removed from archive {Archive}.", name, archiveRtId);
    }

    /// <inheritdoc />
    public async Task UpdateComputedColumnFormulaAsync(OctoObjectId archiveRtId, string name, string formula)
    {
        // Inline variant: prepare like the queued change, then run the backfill in this call.
        var prepared = await PrepareFormulaChangeAsync(
            archiveRtId, name, formula, RecomputeJobState.Running, CancellationToken.None);
        if (prepared.NoOp)
        {
            return;
        }

        await _backfillRunner.RunAsync(archiveRtId, name, prepared.Job, rethrowFailure: true, CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task<RecomputeJobSnapshot?> EnqueueUpdateComputedColumnFormulaAsync(
        OctoObjectId archiveRtId, string name, string formula, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareFormulaChangeAsync(
            archiveRtId, name, formula, RecomputeJobState.Pending, cancellationToken);
        return prepared.Job;
    }

    /// <summary>
    /// Validates a formula change, adds the pending physical column, creates the backfill job and only
    /// then marks the pending formula — the marker the drain and ingest's dual-write look for
    /// (AB#8002). Rejected while a backfill of the column is still queued or running.
    /// </summary>
    private async Task<(bool NoOp, RecomputeJobSnapshot? Job)> PrepareFormulaChangeAsync(
        OctoObjectId archiveRtId, string name, string formula, RecomputeJobState jobState,
        CancellationToken cancellationToken)
    {
        var snapshot = await LoadAsync(archiveRtId);
        if (snapshot.Status != CkArchiveStatus.Activated)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                "change a computed column formula on");
        }

        var target = snapshot.Columns.FirstOrDefault(
            c => c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal));
        if (target is null)
        {
            throw new InvalidOperationException(
                $"Computed column '{name}' does not exist on archive {archiveRtId}.");
        }

        // Rewrite to the physical form BEFORE the no-op check (AB#4779). The stored formula is
        // physical, so comparing the caller's logical spelling against it would always look like a
        // change: re-saving the identical formula from the UI would version the column
        // (power → power__v1 → __v2 …), backfill it and swap the pointer, all for nothing.
        var physicalFormula = await _repository.NormalizeComputedFormulaAsync(
            archiveRtId, snapshot.Columns, formula, cancellationToken);

        if (string.Equals(target.Formula, physicalFormula, StringComparison.Ordinal))
        {
            return (true, null); // no-op: formula unchanged
        }

        // AB#8255: for a queued request (seed re-apply, repeated EnqueueUpdate) the formula already in progress is no new
        // change - the queued backfill finishes it. The inline variant promises a completed change when it returns, so
        // it keeps refusing below while the backfill runs.
        if (jobState == RecomputeJobState.Pending && target.HasPendingFormula
            && string.Equals(target.PendingFormula, physicalFormula, StringComparison.Ordinal))
        {
            return (true, null);
        }

        // AB#8002: one backfill per column at a time. A second change while the first is still queued
        // or running would race it for the same pending physical column.
        if (target.HasPendingFormula || target.ComputedState is ComputedColumnState.Backfilling or ComputedColumnState.Pending)
        {
            throw new ComputedColumnInvalidException(archiveRtId, name,
                $"a backfill of computed column '{name}' is still queued or running; wait until it has finished " +
                "(see the recompute jobs of the archive) before changing the formula again.");
        }

        // Validate the prospective set with the target's formula replaced (catches a now-cyclic or
        // unresolvable reference) before touching anything.
        var prospective = snapshot.Columns
            .Select(c => c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal)
                ? c with { Formula = physicalFormula }
                : c)
            .ToList();
        await _repository.ValidateComputedColumnsAsync(archiveRtId, prospective, cancellationToken);

        using var activity = StreamDataDiagnostics.ActivitySource.StartActivity("archive.updateComputedColumnFormula");
        activity?.SetTag("streamdata.archive.rtid", archiveRtId.ToString());
        activity?.SetTag("streamdata.computedcolumn.name", name);

        // Order matters: add the pending physical column BEFORE marking PendingFormula, so ingest's
        // dual-write (which starts the moment the marker is persisted) never targets a missing column.
        // The job writes the physical form into the column's Formula on the swap — the ingest path
        // evaluates it on every new row (writing the logical spelling there made every later row NULL).
        await _repository.AddPendingComputedColumnStorageAsync(snapshot, name, cancellationToken);
        var job = await _backfillRunner.CreateJobAsync(archiveRtId, name, jobState, RecomputeTrigger.Manual);
        try
        {
            await _store.SetPendingFormulaAsync(archiveRtId, name, physicalFormula);
        }
        catch (Exception ex)
        {
            await _backfillRunner.FailUnstartedJobAsync(job, $"Queuing the backfill failed: {ex.Message}");
            throw;
        }

        _logger.LogInformation(
            "Formula change of computed column '{Column}' on archive {Archive} queued as job {JobId}.",
            name, archiveRtId, job?.RtId);
        return (false, job);
    }

    /// <inheritdoc />
    public async Task<RecomputeJobSnapshot?> RetryComputedColumnBackfillAsync(
        OctoObjectId archiveRtId, string name, CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(archiveRtId);
        if (snapshot.Status != CkArchiveStatus.Activated)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                "retry a computed column backfill on");
        }

        var target = snapshot.Columns.FirstOrDefault(
            c => c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Computed column '{name}' does not exist on archive {archiveRtId}.");

        var active = await _backfillRunner.GetActiveJobAsync(archiveRtId, name);
        if (target.HasPendingFormula || target.ComputedState == ComputedColumnState.Backfilling)
        {
            // Already queued: hand back the queued job, or queue one if it got lost. A live job keeps
            // running; a stale one is adopted by the next drain.
            return active ?? await _backfillRunner.CreateJobAsync(
                archiveRtId, name, RecomputeJobState.Pending, RecomputeTrigger.Manual);
        }

        if (target.ComputedState == ComputedColumnState.Active)
        {
            throw new ComputedColumnInvalidException(archiveRtId, name,
                $"computed column '{name}' is Active; there is no failed backfill to retry. " +
                "To recompute it with another formula, change the formula.");
        }

        // Failed, or Pending left behind by an interrupted add: make sure the physical column exists
        // (idempotent), queue the job, then put the column back into the queue.
        await _repository.AddComputedColumnStorageAsync(snapshot, name, cancellationToken);
        var job = active ?? await _backfillRunner.CreateJobAsync(
            archiveRtId, name, RecomputeJobState.Pending, RecomputeTrigger.Manual);
        await _store.SetComputedColumnStateAsync(archiveRtId, name, ComputedColumnState.Backfilling);

        _logger.LogInformation(
            "Backfill of computed column '{Column}' on archive {Archive} retried from {State} as job {JobId}.",
            name, archiveRtId, target.ComputedState, job?.RtId);
        return job;
    }

    /// <inheritdoc />
    public async Task<RecomputeJobSnapshot?> RepairComputedColumnAsync(
        OctoObjectId archiveRtId, string name, DateTime? from = null, DateTime? to = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await LoadAsync(archiveRtId);
        if (snapshot.Status != CkArchiveStatus.Activated)
        {
            throw new InvalidArchiveStateTransitionException(archiveRtId, snapshot.Status,
                "repair a computed column on");
        }

        var target = snapshot.Columns.FirstOrDefault(
            c => c.IsComputed && string.Equals(c.Name, name, StringComparison.Ordinal))
            ?? throw new InvalidOperationException(
                $"Computed column '{name}' does not exist on archive {archiveRtId}.");

        if (target.ComputedState != ComputedColumnState.Active)
        {
            throw new ComputedColumnInvalidException(archiveRtId, name,
                $"computed column '{name}' is {target.ComputedState}, not Active; a repair only fills NULL cells of an " +
                "active column. Use retryComputedColumnBackfill for a column whose backfill did not complete.");
        }

        var rangeStart = from ?? DateTime.UnixEpoch;
        var rangeEnd = to ?? _clock();
        if (rangeEnd <= rangeStart)
        {
            throw new ComputedColumnInvalidException(archiveRtId, name,
                $"the repair range [{rangeStart:O}, {rangeEnd:O}) is empty.");
        }

        var active = await _backfillRunner.GetActiveRepairJobAsync(archiveRtId, name);
        if (active is not null)
        {
            return active;
        }

        var job = await _backfillRunner.CreateRepairJobAsync(archiveRtId, name, rangeStart, rangeEnd);
        _logger.LogInformation(
            "Repair of computed column '{Column}' on archive {Archive} over [{From:O}, {To:O}) queued as job {JobId}.",
            name, archiveRtId, rangeStart, rangeEnd, job?.RtId);
        return job;
    }

    /// <inheritdoc />
    public Task<int> RunPendingComputedColumnBackfillsAsync(CancellationToken cancellationToken) =>
        _backfillRunner.DrainAsync(cancellationToken);

    private async Task<ArchiveSnapshot> LoadAsync(OctoObjectId archiveRtId)
    {
        var snapshot = await _store.GetAsync(archiveRtId);
        if (snapshot is null)
        {
            throw new ArchiveNotFoundException(archiveRtId);
        }
        return snapshot;
    }

    /// <summary>
    /// Runs the rollup-archives concept §10 activation-time validation when the archive is a
    /// rollup. No-op when no rollup store is wired or when the archive is not a rollup. Loads
    /// <em>every</em> declared source (AB#5157) — its archive view and, for a rollup source, its
    /// rollup view — re-runs every save-time and per-source rule via
    /// <see cref="RollupValidator.ValidateForActivation"/>, then the transitive cycle check over the
    /// tenant's rollups. Throws the matching <see cref="StreamDataException"/> subclass on the first
    /// violation; the caller surfaces the exception via the GraphQL error mapper. Disabling a source
    /// of an activated rollup stays allowed; only activation is gated here.
    /// </summary>
    private async Task ValidateRollupForActivationAsync(OctoObjectId archiveRtId)
    {
        if (_rollupStore is null) return;

        var rollup = await _rollupStore.GetAsync(archiveRtId);
        if (rollup is null) return; // not a rollup, or soft-deleted

        var sources = new List<RollupActivationSource>(rollup.Sources.Count);
        foreach (var reference in rollup.Sources)
        {
            var archive = await _store.GetAsync(reference.SourceArchiveRtId);
            var sourceRollup = archive is null ? null : await _rollupStore.GetAsync(reference.SourceArchiveRtId);
            sources.Add(new RollupActivationSource(reference, archive, sourceRollup));
        }

        RollupValidator.ValidateForActivation(rollup, sources);

        var rollupsByRtId = new Dictionary<OctoObjectId, RollupArchiveSnapshot>();
        await foreach (var existing in _rollupStore.EnumerateAsync())
        {
            rollupsByRtId[existing.RtId] = existing;
        }

        RollupValidator.ValidateNoTransitiveCycle(rollup, rollupsByRtId);
    }

    /// <summary>
    /// Seeds <see cref="RollupArchiveSnapshot.LastAggregatedBucketEnd"/> when a rollup archive
    /// transitions to Activated for the first time. No-op when the archive is not a rollup, when
    /// no rollup store is wired, or when the watermark has already been set (re-activation after
    /// Disabled/Failed must preserve progress). Concept §4.
    /// </summary>
    /// <remarks>
    /// MVP policy: initial watermark = <c>truncate(now - BucketSize)</c> down to the bucket
    /// boundary. Historical source rows that predate activation are deliberately not back-filled
    /// — call <c>rewindRollupWatermark</c> to opt in. The "scan the source for the smallest
    /// timestamp" variant from the concept doc waits on a dedicated repository method.
    /// </remarks>
    private async Task EnsureRollupWatermarkInitialisedAsync(OctoObjectId archiveRtId)
    {
        if (_rollupStore is null) return;

        var rollup = await _rollupStore.GetAsync(archiveRtId);
        if (rollup is null) return; // not a rollup; or soft-deleted
        if (rollup.LastAggregatedBucketEnd is not null) return; // re-activate after disable/failed

        if (rollup.BucketSize <= TimeSpan.Zero)
        {
            _logger.LogWarning(
                "Rollup {RollupRtId}: BucketSize is non-positive ({BucketSize}); skipping initial watermark seed.",
                archiveRtId, rollup.BucketSize);
            return;
        }

        var now = _clock();
        // Reference time-zone for calendar bucket boundaries (AB#4300 / O6); null ⇒ UTC.
        var calendar = BucketCalendar.For(rollup);
        var initialBucketEnd = BucketBoundary.InitialWatermark(now, calendar);

        await _rollupStore.AdvanceWatermarkAsync(archiveRtId, initialBucketEnd);

        _logger.LogInformation(
            "Rollup {RollupRtId}: initial watermark seeded to {Watermark:O} (bucketSize={BucketSize}, alignment={Alignment})",
            archiveRtId, initialBucketEnd, rollup.BucketSize, rollup.BucketAlignment);
    }

    /// <summary>
    /// Self-heal for the inherited mandatory <c>Archive.Columns</c> attribute on rollups
    /// (AB#4771/AB#4772): entities seeded via ImportRt may lack it entirely, which breaks the
    /// non-null <c>columns</c> GraphQL field for the whole archives list. The store persists the
    /// derived aggregate columns when missing; a failure is logged but never blocks activation —
    /// the read path stays authoritative via re-derivation from the aggregations either way.
    /// </summary>
    private async Task EnsureRollupColumnsPersistedAsync(OctoObjectId archiveRtId)
    {
        if (_rollupStore is null) return;

        try
        {
            if (await _rollupStore.TryPersistDerivedColumnsAsync(archiveRtId))
            {
                _logger.LogInformation(
                    "Rollup {RollupRtId}: persisted derived aggregate columns onto the entity (missing Columns attribute healed).",
                    archiveRtId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Rollup {RollupRtId}: failed to persist derived aggregate columns; continuing activation.",
                archiveRtId);
        }
    }

    private async Task EnsureCrateProvisionedAsync(ArchiveSnapshot snapshot)
    {
        using var activity = StreamDataDiagnostics.ActivitySource.StartActivity("archive.activate");
        activity?.SetTag("streamdata.archive.rtid", snapshot.RtId.ToString());
        activity?.SetTag("streamdata.archive.from_status", snapshot.Status.ToString());

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await _repository.EnsureArchiveCreatedAsync(snapshot);

            stopwatch.Stop();
            StreamDataDiagnostics.ActivationDurationMs.Record(stopwatch.Elapsed.TotalMilliseconds,
                new("archive", snapshot.RtId.ToString()),
                new("outcome", "success"));
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            StreamDataDiagnostics.ActivationDurationMs.Record(stopwatch.Elapsed.TotalMilliseconds,
                new("archive", snapshot.RtId.ToString()),
                new("outcome", "failed"));
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);

            // No archive id and no engine message at Warning or above: a caller of the archive fallback path must not
            // learn a target id through the service logs, and a CrateDB message may name the table (derived from the
            // id). The id and the exception go to Debug; the archive's status reason and the trace keep the diagnosis.
            _logger.LogError(
                "Provisioning the CrateDB table of an archive failed (was {FromStatus}, {ExceptionType}); the archive id " +
                "and the engine message are logged at Debug and kept in the archive's status reason and the trace",
                snapshot.Status, ex.GetType().Name);
            _logger.LogDebug(ex,
                "Failed to provision Crate table for archive {ArchiveRtId} (was {FromStatus})",
                snapshot.RtId, snapshot.Status);

            // An archive that is already Activated keeps its status: the table it writes to exists
            // and is unchanged, only the reconciliation of a newly declared column failed. Flipping
            // it to Failed would turn a transient catalogue or DDL error into an outage, because a
            // non-activated archive refuses every write. The caller still gets the exception.
            if (snapshot.Status == CkArchiveStatus.Activated)
            {
                throw new ArchiveActivationFailedException(snapshot.RtId, ex);
            }

            // Best-effort flip to Failed so the studio reflects reality. If this also fails the
            // outer exception still surfaces; the next reconciliation pass (T23) closes the loop.
            try
            {
                // AB#6247: the reason is kept on the archive (Archive.StatusReason), not only in the log.
                await _store.SetStatusAsync(snapshot.RtId, CkArchiveStatus.Failed,
                    Truncate($"Provisioning the CrateDB table failed: {ex.Message}"), []);
                await _audit.RecordTransitionAsync(_tenantId, snapshot.RtId, snapshot.Status, CkArchiveStatus.Failed, ex.Message);

                StreamDataDiagnostics.StatusTransitions.Add(1,
                    new("archive", snapshot.RtId.ToString()),
                    new("from", snapshot.Status.ToString()),
                    new("to", CkArchiveStatus.Failed.ToString()));
            }
            catch (Exception bookkeepingEx)
            {
                _logger.LogError(
                    "Recording the Failed status of an archive after an activation error failed ({ExceptionType}); the " +
                    "archive id and the error are logged at Debug",
                    bookkeepingEx.GetType().Name);
                _logger.LogDebug(bookkeepingEx,
                    "Failed to record Failed status for archive {ArchiveRtId} after activation error",
                    snapshot.RtId);
            }

            throw new ArchiveActivationFailedException(snapshot.RtId, ex);
        }
    }

    /// <summary>
    ///     Writes the status and its reason in one store call (AB#6247): a transition to Failed carries the reason and
    ///     the Hidden columns; every other transition uses the plain status write, which clears both. The audit event
    ///     carries the same reason.
    /// </summary>
    private async Task TransitionAsync(ArchiveSnapshot from, CkArchiveStatus toStatus, string? reason = null,
        IReadOnlyList<string>? hiddenColumns = null)
    {
        if (reason is null && (hiddenColumns is null || hiddenColumns.Count == 0))
        {
            // No reason: the plain write, which clears a recorded reason in stores that keep one.
            await _store.SetStatusAsync(from.RtId, toStatus);
        }
        else
        {
            await _store.SetStatusAsync(from.RtId, toStatus, reason, hiddenColumns ?? []);
        }

        await _audit.RecordTransitionAsync(_tenantId, from.RtId, from.Status, toStatus, reason);

        StreamDataDiagnostics.StatusTransitions.Add(1,
            new("archive", from.RtId.ToString()),
            new("from", from.Status.ToString()),
            new("to", toStatus.ToString()));

        _logger.LogInformation(
            "CkArchive {ArchiveRtId} transitioned {FromStatus} → {ToStatus}",
            from.RtId, from.Status, toStatus);
    }
}
