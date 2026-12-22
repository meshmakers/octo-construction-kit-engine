using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.BlueprintCatalogs;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.CkModelMigrations;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Meshmakers.Octo.Runtime.Engine.Exchange;
using Meshmakers.Octo.Runtime.Engine.StreamData;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>
/// Implements blueprint application to tenants.
/// </summary>
internal partial class BlueprintService : IBlueprintService
{
    private readonly ICkCacheService _ckCacheService;
    private readonly IBlueprintCatalogManager _blueprintCatalogManager;
    private readonly ITenantBlueprintHistory _blueprintHistory;
    private readonly IBlueprintMigrationExecutor _migrationExecutor;
    private readonly IBlueprintMigrationParser _migrationParser;
    private readonly ICkModelUpgradeService _ckModelUpgradeService;
    private readonly IRuntimeRepositoryProvider _runtimeRepositoryProvider;
    // One import command per blueprint apply: the command keeps the state of the import that runs on it (queues,
    // duplicate check, guard entries, skipped edges, archive changes), and one BlueprintService applies blueprints to
    // many tenants at the same time (parallel tenant setup on startup).
    private readonly Func<IImportRtModelCommand> _importRtModelCommandFactory;
    private readonly IRtYamlSerializer _rtYamlSerializer;
    private readonly IBlueprintNotifications _notifications;
    private readonly IBlueprintDependencyResolver _dependencyResolver;
    private readonly ITenantBlueprintInstallations _installations;
    private readonly IBlueprintVariableProvider _variableProvider;
    private readonly IBlueprintDraftValidator? _draftValidator;
    private readonly IBlueprintCkUpgradeGuard? _ckUpgradeGuard;
    private readonly IReadOnlyList<IBlueprintSeedGuard> _seedGuards;
    private readonly BlueprintArchiveActivator _archiveActivator;
    private readonly IBlueprintSnapshotStore? _snapshotStore;
    private readonly BlueprintSnapshotOptions _snapshotOptions;
    private readonly ICatalogService? _ckCatalogService;
    private readonly ICkMigrationContentProvider? _migrationContentProvider;
    private readonly ILogger<BlueprintService> _logger;

    // System CK attribute identifiers for blueprint tracking.
    // RtCkId is "{ModelId}/{ElementId}" — the attribute lives at the model
    // level (compiled CkAttributeId = "System-2.x.x/RtBlueprintSource-1"),
    // so the element id is just the bare attribute name. The fact that the
    // attribute is *declared* on the Entity type does not appear in its id.
    private static readonly RtCkId<CkAttributeId> RtBlueprintSourceAttrId =
        new("System/RtBlueprintSource");

    private static readonly RtCkId<CkAttributeId> RtBlueprintLockedAttrId =
        new("System/RtBlueprintLocked");

    private static readonly RtCkId<CkAttributeId> RtBlueprintAppliedAtAttrId =
        new("System/RtBlueprintAppliedAt");

    /// <summary>
    /// Creates a new instance of <see cref="BlueprintService"/>
    /// </summary>
    public BlueprintService(
        ICkCacheService ckCacheService,
        IBlueprintCatalogManager blueprintCatalogManager,
        ITenantBlueprintHistory blueprintHistory,
        IBlueprintMigrationExecutor migrationExecutor,
        IBlueprintMigrationParser migrationParser,
        ICkModelUpgradeService ckModelUpgradeService,
        IRuntimeRepositoryProvider runtimeRepositoryProvider,
        Func<IImportRtModelCommand> importRtModelCommandFactory,
        IRtYamlSerializer rtYamlSerializer,
        IBlueprintNotifications notifications,
        IBlueprintDependencyResolver dependencyResolver,
        ITenantBlueprintInstallations installations,
        IBlueprintVariableProvider variableProvider,
        ILogger<BlueprintService> logger,
        IBlueprintCkUpgradeGuard? ckUpgradeGuard = null,
        IStreamDataTenantServicesProvider? streamDataServices = null,
        IBlueprintDraftValidator? draftValidator = null,
        IEnumerable<IBlueprintSeedGuard>? seedGuards = null,
        IBlueprintSnapshotStore? snapshotStore = null,
        IOptions<BlueprintSnapshotOptions>? snapshotOptions = null,
        ICatalogService? ckCatalogService = null,
        ICkMigrationContentProvider? migrationContentProvider = null)
    {
        _snapshotStore = snapshotStore;
        _snapshotOptions = snapshotOptions?.Value ?? new BlueprintSnapshotOptions();
        _ckCatalogService = ckCatalogService;
        _migrationContentProvider = migrationContentProvider;
        _ckCacheService = ckCacheService;
        _blueprintCatalogManager = blueprintCatalogManager;
        _blueprintHistory = blueprintHistory;
        _migrationExecutor = migrationExecutor;
        _migrationParser = migrationParser;
        _ckModelUpgradeService = ckModelUpgradeService;
        _runtimeRepositoryProvider = runtimeRepositoryProvider;
        _importRtModelCommandFactory = importRtModelCommandFactory;
        _rtYamlSerializer = rtYamlSerializer;
        _notifications = notifications;
        _dependencyResolver = dependencyResolver;
        _installations = installations;
        _variableProvider = variableProvider;
        _logger = logger;
        _ckUpgradeGuard = ckUpgradeGuard;
        _draftValidator = draftValidator;
        _seedGuards = seedGuards?.ToList() ?? [];
        // AB#7991: without a stream-data backend new archives of a seed stay Created, reported per archive.
        _archiveActivator = new BlueprintArchiveActivator(streamDataServices, logger);
    }

    /// <summary>
    /// Log scope of one blueprint apply: tenant and blueprint id on every line written inside it, also by the import
    /// command, so lines of tenant applies that run at the same time can be told apart.
    /// </summary>
    private IDisposable? BeginApplyLogScope(string tenantId, BlueprintId blueprintId) =>
        _logger.BeginScope(new Dictionary<string, object>
        {
            ["TenantId"] = tenantId,
            ["BlueprintId"] = blueprintId.ToString()
        });

    /// <summary>
    /// Stamps blueprint provenance attributes on every entity in the seed root.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>rtBlueprintSource</c> and <c>rtBlueprintAppliedAt</c> are always set to the
    /// blueprint id and the apply timestamp respectively — they describe the apply
    /// operation, not the entity's data, so the seed cannot override them.
    /// </para>
    /// <para>
    /// <c>rtBlueprintLocked</c> defaults to <c>true</c> (the entity is managed by the
    /// blueprint), but a seed can explicitly set it to <c>false</c> to mark an entity
    /// as user-modifiable. Those values are preserved here.
    /// </para>
    /// </remarks>
    private static void StampBlueprintTags(
        RtModelRootTcDto root,
        BlueprintId blueprintId,
        DateTime appliedAt)
    {
        foreach (var entity in root.Entities)
        {
            SetOrReplaceAttribute(entity, RtBlueprintSourceAttrId, blueprintId.FullName);
            SetOrReplaceAttribute(entity, RtBlueprintAppliedAtAttrId, appliedAt);
            SetAttributeIfMissing(entity, RtBlueprintLockedAttrId, true);
        }
    }

    private static void SetOrReplaceAttribute(
        RtEntityTcDto entity,
        RtCkId<CkAttributeId> attributeId,
        object value)
    {
        var existing = entity.Attributes.FirstOrDefault(a => a.Id.Equals(attributeId));
        if (existing != null)
        {
            existing.Value = value;
        }
        else
        {
            entity.Attributes.Add(new RtAttributeTcDto { Id = attributeId, Value = value });
        }
    }

    private static void SetAttributeIfMissing(
        RtEntityTcDto entity,
        RtCkId<CkAttributeId> attributeId,
        object value)
    {
        if (entity.Attributes.All(a => !a.Id.Equals(attributeId)))
        {
            entity.Attributes.Add(new RtAttributeTcDto { Id = attributeId, Value = value });
        }
    }

    /// <summary>
    /// Records the live installation row for a blueprint.
    /// </summary>
    /// <remarks>
    /// The persistence layer replaces the row wholesale (see
    /// <c>EntityTenantBlueprintInstallations.UpsertAsync</c>), so every field that is not
    /// passed explicitly must be carried over from <paramref name="existing"/> or it is
    /// silently lost. <see cref="BlueprintInstallation.InstalledAt"/> is the first-install
    /// timestamp and is never overwritten.
    /// </remarks>
    /// <param name="tenantId">The tenant that carries the installation.</param>
    /// <param name="blueprintId">The blueprint id that is now in effect.</param>
    /// <param name="existing">
    /// The current row for the same blueprint name, or <c>null</c> when the blueprint is
    /// not yet recorded on the tenant.
    /// </param>
    /// <param name="isDependency">
    /// <c>true</c> when the blueprint is only present as a transitive dependency.
    /// </param>
    /// <param name="resolvedDependencies">
    /// The dependency closure to record, or <c>null</c> to keep the list of
    /// <paramref name="existing"/> — the update path does not re-resolve blueprint
    /// dependencies.
    /// </param>
    /// <param name="timestampUtc">
    /// Timestamp of the operation; also used as <c>InstalledAt</c> for a fresh row.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    private async Task UpsertInstallationAsync(
        string tenantId,
        BlueprintId blueprintId,
        BlueprintInstallation? existing,
        bool isDependency,
        IReadOnlyList<BlueprintId>? resolvedDependencies,
        DateTime timestampUtc,
        CancellationToken cancellationToken)
    {
        var installation = new BlueprintInstallation
        {
            BlueprintId = blueprintId,
            // MapToInstallation falls back to DateTime.MinValue when the attribute is
            // missing on the stored entity — never persist that back.
            InstalledAt = existing != null && existing.InstalledAt != default
                ? existing.InstalledAt
                : timestampUtc,
            LastUpdatedAt = timestampUtc,
            IsDependency = isDependency,
            SeedDataChecksum = existing?.SeedDataChecksum,
            ResolvedDependencies = (resolvedDependencies ?? existing?.ResolvedDependencies ?? [])
                .ToList()
        };

        await _installations.UpsertAsync(tenantId, installation, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<BlueprintApplicationResult> ApplyBlueprintAsync(
        string tenantId,
        BlueprintId blueprintId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        return ApplyBlueprintAsync(tenantId, blueprintId, new BlueprintApplyOptions { Force = force },
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BlueprintApplicationResult> ApplyBlueprintAsync(
        string tenantId,
        BlueprintId blueprintId,
        BlueprintApplyOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // Every log line of this apply carries the tenant and the blueprint (a dependency's seed import opens its own
        // scope with the dependency's id).
        using var logScope = BeginApplyLogScope(tenantId, blueprintId);
        var force = options.Force;
        IReadOnlyList<BlueprintCkUpgradeBlocker> forcedCkBlockers = [];
        IReadOnlyList<string> judgedCkUpdateSet = [];
        var operationResult = new OperationResult();
        var loadedCkModels = new List<CkModelIdVersionRange>();
        var appliedSeedDataFiles = new List<string>();
        var entitiesCreated = 0;
        var correlationId = Guid.NewGuid();
        var applicationMode = force ? BlueprintApplicationMode.ReApply : BlueprintApplicationMode.Initial;
        var snapshotLocks = new List<SnapshotLock>();
        var snapshots = new Dictionary<string, SnapshotPlan>();
        var archiveCandidates = new List<BlueprintArchiveCandidate>();

        try
        {
            _logger.LogInformation("Applying blueprint {BlueprintId} to tenant {TenantId}",
                blueprintId, tenantId);

            // 1. Resolve the full dependency closure (topo-sorted; deps first, root last).
            var resolution = await _dependencyResolver
                .ResolveAsync(blueprintId, cancellationToken).ConfigureAwait(false);

            if (!resolution.Success)
            {
                foreach (var conflict in resolution.Conflicts)
                {
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Error,
                        null,
                        50,
                        $"{conflict.ConflictType}: {conflict.Description}"));
                }
                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            foreach (var warning in resolution.Warnings)
            {
                operationResult.AddMessage(new OperationMessage(
                    MessageLevel.Warning, null, 51, warning));
            }

            // 1b. Resolve the tenant variable context once and gate the root blueprint on
            //     its `requires:` block. Skipping is a successful no-op — no install row,
            //     no seed data, no history entry — so callers iterating over a list of
            //     blueprints can rely on WasSkipped to distinguish "filtered out" from
            //     "applied". `requires:` is intentionally not evaluated on transitive deps:
            //     a dep that ships seed data is presumed to be required by every consumer,
            //     and re-evaluating its preconditions would only invite half-installed
            //     deployments. Authors who need per-tenant variation should split the
            //     blueprint, not gate its dependencies.
            var variables = await _variableProvider.GetVariablesAsync(tenantId, cancellationToken)
                .ConfigureAwait(false);

            var rootBlueprint = resolution.InstallOrder.FirstOrDefault(bp => bp.BlueprintId.Equals(blueprintId));
            if (rootBlueprint?.Requires is { Count: > 0 } requires)
            {
                var mismatch = RequiresEvaluator.FindMismatch(requires, variables);
                if (mismatch != null)
                {
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Info, null, 28,
                        $"Blueprint {blueprintId} skipped: {mismatch}"));
                    _logger.LogInformation(
                        "Blueprint {BlueprintId} skipped for tenant {TenantId}: {Reason}",
                        blueprintId, tenantId, mismatch);
                    return BlueprintApplicationResult.Skipped(tenantId, blueprintId, mismatch, operationResult);
                }
            }

            // 1c. A dependency range floor is a MINIMUM, never a target. When the tenant already
            //     runs a dependency in a newer version than the catalog resolution picked, keep it
            //     as long as it satisfies every declared range: no seed re-import of the older
            //     version, no installation-row rewrite, no CK floors from the older manifest.
            //     Without this, (force-)installing e.g. Simulation-2.8.1 (Base-[2.10,3.0)) on a
            //     tenant with Base-2.11.0 re-applied Base-2.10.0 and recorded it as installed.
            //     A newer installed version OUTSIDE a declared range is a conflict — fail instead
            //     of silently downgrading.
            var keptDependencies = await FindNewerInstalledDependenciesAsync(
                    tenantId, blueprintId, resolution, operationResult, cancellationToken)
                .ConfigureAwait(false);
            if (operationResult.HasErrors)
            {
                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            // 2. Aggregate all CK model dependencies across the install order. AB#11123: a model declared by several
            //    blueprints gets the intersection of their ranges (highest floor, lowest ceiling), independent of the
            //    install order - the first declaration used to win, so a dependency's lower floor hid the root's
            //    higher one and the installed model was never lifted. Ranges that do not overlap stop the apply
            //    before anything is installed.
            var ckAggregation = CkModelDependencyAggregator.Aggregate(resolution.InstallOrder
                .Where(bp => !keptDependencies.ContainsKey(bp.BlueprintId.Name)));
            if (ckAggregation.Conflicts.Count > 0)
            {
                foreach (var conflict in ckAggregation.Conflicts)
                {
                    operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 76,
                        $"{conflict} Nothing was installed."));
                }

                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            var aggregatedCkDeps = ckAggregation.Dependencies.ToList();

            // 2a. AB#7991: System.StreamData is service-managed (installed by EnableStreamData only) and the catalogs do
            //     not offer the floor a blueprint declares. On a tenant without stream data the dependency can be neither
            //     satisfied nor installed: leave it out of the apply (the seed's archives are left out too, see
            //     ApplySeedDataForBlueprintAsync) and warn, instead of failing the whole install.
            if (aggregatedCkDeps.Any(d => BlueprintStreamDataGate.IsStreamDataModel(d.Name))
                && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                aggregatedCkDeps = BlueprintStreamDataGate.WithoutStreamDataModel(aggregatedCkDeps);
                operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, null, 72,
                    BlueprintStreamDataGate.ModelSkippedWarning(tenantId)));
            }

            loadedCkModels.AddRange(aggregatedCkDeps);

            // 2a'. The shared draft validator judges the root blueprint before anything is installed. Only
            //      findings that would make the install fail anyway refuse it (manifest, seed files, CK ranges without
            //      a floor); every other finding - also a CK range no catalog offers - is a warning in the result, so a
            //      blueprint that installed before still installs.
            await AddDraftValidationFindingsAsync(blueprintId, operationResult, cancellationToken).ConfigureAwait(false);
            if (operationResult.HasErrors)
            {
                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            // 2a''. AB#6550: the host's seed guards judge the seed of every blueprint this apply imports (the root and
            //       every dependency it brings in) before anything is written. A refusal or a failing guard stops the
            //       apply; nothing is installed.
            if (_seedGuards.Count > 0)
            {
                var seedsToJudge = await SelectSeedsToImportAsync(tenantId, blueprintId, force, resolution.InstallOrder,
                        keptDependencies, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var (blueprint, operation) in seedsToJudge)
                {
                    await EvaluateSeedGuardsAsync(tenantId, blueprintId, blueprint, operation, variables,
                            operationResult, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (operationResult.HasErrors)
                {
                    await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                    return BlueprintApplicationResult.Failed(operationResult);
                }
            }

            // 2b. AB#6672: a CK model the tenant runs in a version OUTSIDE the declared range (e.g. System 3.0.0
            //     against [2.4,3.0)) stops the apply before anything is installed. A newer version inside the range
            //     is kept by the install step; an older one (below the floor) is installed.
            await AddOutOfRangeInstalledCkModelErrorsAsync(tenantId, blueprintId, aggregatedCkDeps, operationResult,
                cancellationToken).ConfigureAwait(false);
            if (operationResult.HasErrors)
            {
                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            // 2c. AB#6871: tenant upgrade guard. The CK models this apply installs or raises are judged as ONE set
            //     against what the tenant holds, before the first model is installed: a blocked set is refused
            //     (installation records, CK models and runtime data stay as they were) unless the caller forces it.
            if (options.CkUpgradeGuard != BlueprintCkUpgradeGuardMode.Off && _ckUpgradeGuard != null)
            {
                CkUpgradeGuardOutcome outcome;
                try
                {
                    outcome = await EvaluateCkUpgradeGuardAsync(tenantId, aggregatedCkDeps, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex,
                        "The CK upgrade guard could not judge blueprint {BlueprintId} for tenant {TenantId}",
                        blueprintId, tenantId);
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Error, null, 54,
                        $"The CK upgrade guard could not judge the CK models of blueprint '{blueprintId.FullName}': " +
                        $"{ex.Message}. Nothing was changed."));
                    await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                    return BlueprintApplicationResult.CkUpgradeGuardFailure(operationResult);
                }

                judgedCkUpdateSet = outcome.UpdateSet;
                if (outcome.Blockers.Count > 0)
                {
                    if (options.CkUpgradeGuard == BlueprintCkUpgradeGuardMode.Enforce)
                    {
                        operationResult.AddMessage(new OperationMessage(
                            MessageLevel.Error, null, 55, DescribeRefusal(blueprintId, outcome)));
                        await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                        return BlueprintApplicationResult.CkUpgradeBlocked(
                            tenantId, blueprintId, outcome.UpdateSet, outcome.Blockers, operationResult);
                    }

                    forcedCkBlockers = outcome.Blockers;
                    _logger.LogInformation(
                        "Blueprint {BlueprintId} is applied to tenant {TenantId} although its CK models break {Count} installed model(s) (forced)",
                        blueprintId, tenantId, outcome.Blockers.Count);
                }
            }

            // 2d. AB#11302: save what the install overwrites in blueprints that are installed already, before the first
            //     change. Off unless the caller asks for it, so service-managed applies at start stay as they are.
            snapshots = await SaveInstallSnapshotsAsync(tenantId, blueprintId, options, resolution, keptDependencies,
                variables, aggregatedCkDeps, operationResult, snapshotLocks, cancellationToken).ConfigureAwait(false);
            if (operationResult.HasErrors)
            {
                await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                return BlueprintApplicationResult.Failed(operationResult);
            }

            // 3. Install missing CK model schemas into the tenant. The blueprint contract
            //    promises that ckModelDependencies are auto-imported on apply
            //    (docs/blueprints.md); UpgradeModelsAsync only runs in-place version
            //    migrations, so we have to materialize the schema first. The provider
            //    implementation is idempotent — an already-installed model is a cheap
            //    no-op aside from any pending migration retry.
            foreach (var dep in aggregatedCkDeps)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var targetVersion = dep.ModelVersionRange.MinVersion;
                if (targetVersion == null)
                {
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Error, null, 24,
                        $"CK model dependency '{dep.Name}' has no minimum version in range '{dep.ModelVersionRange}'"));
                    await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                    return BlueprintApplicationResult.Failed(operationResult);
                }

                var concreteModelId = new CkModelId(dep.Name, targetVersion.ToString()!);

                try
                {
                    await _runtimeRepositoryProvider.EnsureCkModelInstalledAsync(
                            tenantId, concreteModelId, operationResult, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex,
                        "Failed to install CK model {ModelId} into tenant {TenantId}",
                        concreteModelId, tenantId);
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Error, null, 24,
                        $"Failed to install CK model '{concreteModelId}': {ex.Message}"));
                }

                if (operationResult.HasErrors || operationResult.HasFatalErrors)
                {
                    await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                    return BlueprintApplicationResult.Failed(operationResult);
                }
            }

            // 4. Run CK model migrations for any deps that are at an older version on the tenant.
            // No inline tenant backup here: backups are the infrastructure layer's job
            // (mongodump cronjobs / MongoDB Atlas snapshots / velero, etc.), not
            // synthesized from the service pod on every CK bump.
            if (aggregatedCkDeps.Count > 0)
            {
                var upgradeResult = await _ckModelUpgradeService.UpgradeModelsAsync(
                        tenantId,
                        aggregatedCkDeps,
                        new CkMigrationOptions { DryRun = false, ContinueOnError = false },
                        null,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!upgradeResult.Success)
                {
                    foreach (var error in upgradeResult.Errors)
                    {
                        operationResult.AddMessage(new OperationMessage(
                            MessageLevel.Error, null, 25, $"CK model migration failed: {error}"));
                    }
                    await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                    return BlueprintApplicationResult.Failed(operationResult);
                }

                foreach (var warning in upgradeResult.Warnings)
                {
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Warning, null, 26, $"CK model migration: {warning}"));
                }
            }

            // 5. Load the in-memory CK cache for the tenant. EnsureCkModelInstalledAsync may
            //    have unloaded the cache as part of installing a new schema; downstream steps
            //    (seed import, ValidateCkModels) need the model graph populated. The load is
            //    idempotent at the storage layer.
            var tenantRepository = await _runtimeRepositoryProvider
                .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
            if (tenantRepository != null)
            {
                await tenantRepository.LoadCacheForTenantAsync(_ckCacheService).ConfigureAwait(false);
            }
            else if (!_ckCacheService.IsTenantLoaded(tenantId))
            {
                // No storage-managed repository (e.g. in-memory test setup) and the cache
                // entry hasn't been pre-seeded by the test fixture — fall back to an empty
                // cache entry so downstream type lookups have somewhere to write.
                _ckCacheService.CreateTenant(tenantId);
                _logger.LogDebug("Created tenant {TenantId} (no storage repository)", tenantId);
            }

            foreach (var snapshot in snapshots.Values)
            {
                await CorrectSnapshotVerdictAsync(tenantId, snapshot, cancellationToken).ConfigureAwait(false);
            }

            // 4. Walk the topo-sorted install order. Each blueprint becomes its own
            //    installation row; dependencies are tagged IsDependency = true so
            //    uninstall can refcount.
            var rootDependencyIds = new List<BlueprintId>();

            foreach (var blueprint in resolution.InstallOrder)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var isRoot = blueprint.BlueprintId.Equals(blueprintId);

                if (!isRoot && keptDependencies.TryGetValue(blueprint.BlueprintId.Name, out var keptId))
                {
                    rootDependencyIds.Add(keptId);
                    continue;
                }

                var existing = await _installations
                    .GetByBlueprintNameAsync(tenantId, blueprint.BlueprintId.Name, cancellationToken)
                    .ConfigureAwait(false);

                // Idempotent skip: same version already on the tenant, no --force,
                // and it's a transitive dep (not the explicitly-requested root).
                if (existing != null
                    && existing.BlueprintId.Equals(blueprint.BlueprintId)
                    && !(isRoot && force))
                {
                    if (!isRoot)
                    {
                        rootDependencyIds.Add(blueprint.BlueprintId);
                        _logger.LogDebug(
                            "Dependency {BlueprintId} already installed on tenant {TenantId}, skipping",
                            blueprint.BlueprintId, tenantId);
                        continue;
                    }
                    // Root with no force and already installed: still re-stamp to refresh
                    // LastUpdatedAt / dependency list, but skip seed-data import.
                }

                // 4a. Seed-data import (skipped on idempotent root that's just being
                //     re-recorded with refreshed metadata).
                var willImportSeed = existing == null
                    || !existing.BlueprintId.Equals(blueprint.BlueprintId)
                    || (isRoot && force);

                if (willImportSeed)
                {
                    await RenewSnapshotLockAsync(tenantId,
                        snapshotLocks.Find(l => l.BlueprintName == blueprint.BlueprintId.Name), cancellationToken)
                        .ConfigureAwait(false);
                    var perBlueprintEntities = await ApplySeedDataForBlueprintAsync(
                        tenantId, blueprint, variables, operationResult, appliedSeedDataFiles,
                        existing?.BlueprintId, archiveCandidates,
                        snapshots.GetValueOrDefault(blueprint.BlueprintId.Name), cancellationToken)
                        .ConfigureAwait(false);

                    if (operationResult.HasErrors)
                    {
                        await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
                        return BlueprintApplicationResult.Failed(operationResult);
                    }

                    entitiesCreated += perBlueprintEntities;
                }

                // 4b. Record the installation row.
                await UpsertInstallationAsync(
                        tenantId,
                        blueprint.BlueprintId,
                        existing,
                        isDependency: !isRoot,
                        resolvedDependencies: isRoot ? rootDependencyIds : [],
                        DateTime.UtcNow,
                        cancellationToken)
                    .ConfigureAwait(false);

                if (!isRoot)
                {
                    rootDependencyIds.Add(blueprint.BlueprintId);
                }
            }

            // 4c. AB#7991: activate the archives the seeds created (raw first, rollups in source order) and queue the
            //     backfill of new rollups. The seeds are committed; a failure is reported per archive, never fails
            //     the apply.
            var archiveActivations = await ActivateNewArchivesAsync(tenantId, archiveCandidates,
                    warning => operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, null, 71, warning)),
                    cancellationToken)
                .ConfigureAwait(false);
            if (archiveActivations.Count > 0)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Info, null, 70,
                    DescribeArchiveActivations(archiveActivations)));
            }

            // 5. Append a single history entry for the root operation.
            var blueprintInfo = new TenantBlueprintInfo
            {
                BlueprintId = blueprintId,
                AppliedAt = DateTime.UtcNow,
                ApplicationMode = applicationMode,
                EntitiesCreated = entitiesCreated,
                EntitiesUpdated = 0,
                EntitiesDeleted = 0
            };

            await _blueprintHistory.AddEntryAsync(tenantId, blueprintInfo, cancellationToken)
                .ConfigureAwait(false);

            _logger.LogInformation(
                "Blueprint {BlueprintId} applied to tenant {TenantId}: {InstallCount} blueprints installed, {SeedDataCount} seed files imported",
                blueprintId, tenantId, resolution.InstallOrder.Count, appliedSeedDataFiles.Count);

            await _notifications.NotifyAppliedAsync(
                new BlueprintAppliedNotification(
                    tenantId,
                    blueprintId,
                    applicationMode,
                    EntitiesAdded: entitiesCreated,
                    EntitiesUpdated: 0,
                    EntitiesDeleted: 0,
                    correlationId,
                    DateTime.UtcNow)
                {
                    // AB#9578: the CK models the blueprint and the blueprints resolved for it declare, kept
                    // dependencies included, before the stream-data gate - the need of the blueprint, not what
                    // this apply installed.
                    CkModelDependencies = CkModelDependencyNames(resolution.InstallOrder
                        .SelectMany(bp => bp.CkModelDependencies ?? []))
                },
                cancellationToken).ConfigureAwait(false);

            foreach (var snapshot in snapshots.Values)
            {
                await FinishSnapshotAsync(tenantId, snapshot,
                    warning => operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, null,
                        SnapshotMessageNumber, warning)), cancellationToken).ConfigureAwait(false);
                foreach (var line in DescribeReversibility(snapshot.Snapshot.Reversibility,
                             NotRestorable(snapshot.Snapshot).ToList()))
                {
                    operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, snapshot.Snapshot.BlueprintName,
                        NotReversibleMessageNumber, line));
                }
            }

            var applied = BlueprintApplicationResult.Success(
                tenantId,
                blueprintId,
                loadedCkModels,
                appliedSeedDataFiles,
                entitiesCreated,
                operationResult,
                forcedCkBlockers,
                judgedCkUpdateSet,
                archiveActivations);
            applied.Snapshots = snapshots.Values.Select(s => s.Snapshot).Select(s => new BlueprintSnapshotReference
            {
                SnapshotId = s.Id.Length == 0 ? null : s.Id,
                BlueprintName = s.BlueprintName,
                Reversibility = s.Reversibility
            }).ToList();
            return applied;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying blueprint {BlueprintId} to tenant {TenantId}",
                blueprintId, tenantId);

            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error,
                null,
                30,
                $"Failed to apply blueprint: {ex.Message}"));

            await NotifyApplyFailedAsync(tenantId, blueprintId, operationResult, correlationId).ConfigureAwait(false);
            return BlueprintApplicationResult.Failed(operationResult);
        }
        finally
        {
            foreach (var snapshot in snapshots.Values)
            {
                await ReplaceIncompleteSnapshotAsync(tenantId, snapshot).ConfigureAwait(false);
            }

            foreach (var held in snapshotLocks)
            {
                await ReleaseSnapshotLockAsync(tenantId, held).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// AB#9578: the distinct names of <paramref name="dependencies"/>, sorted ordinally, for the
    /// <c>CkModelDependencies</c> of the applied and updated notifications.
    /// </summary>
    internal static IReadOnlyList<string> CkModelDependencyNames(IEnumerable<CkModelIdVersionRange> dependencies) =>
        dependencies
            .Select(d => d.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Finds dependencies (never the root) the tenant already runs in a version newer than the one
    /// <paramref name="resolution"/> picked. In-range ones are returned (name -> installed id) and
    /// must be kept; an out-of-range one adds an error to <paramref name="operationResult"/>.
    /// </summary>
    private async Task<Dictionary<string, BlueprintId>> FindNewerInstalledDependenciesAsync(
        string tenantId,
        BlueprintId rootBlueprintId,
        BlueprintResolutionResult resolution,
        OperationResult operationResult,
        CancellationToken cancellationToken)
    {
        var kept = new Dictionary<string, BlueprintId>(StringComparer.Ordinal);

        foreach (var blueprint in resolution.InstallOrder)
        {
            var resolvedId = blueprint.BlueprintId;
            if (resolvedId.Equals(rootBlueprintId))
            {
                continue;
            }

            var installed = await _installations
                .GetByBlueprintNameAsync(tenantId, resolvedId.Name, cancellationToken)
                .ConfigureAwait(false);
            if (installed == null || installed.BlueprintId.CompareTo(resolvedId) <= 0)
            {
                continue;
            }

            var ranges = resolution.DependencyRanges.TryGetValue(resolvedId.Name, out var declared)
                ? declared
                : [];
            var violated = ranges.FirstOrDefault(r =>
                !r.BlueprintVersionRange.IsSatisfiedBy(installed.BlueprintId.Version));
            if (violated != null)
            {
                operationResult.AddMessage(new OperationMessage(
                    MessageLevel.Error, null, 52,
                    $"Blueprint '{rootBlueprintId.FullName}' requires '{violated.FullName}', but tenant " +
                    $"'{tenantId}' runs '{installed.BlueprintId.FullName}'. Refusing to downgrade an " +
                    "installed dependency; update or uninstall it explicitly."));
                continue;
            }

            kept[resolvedId.Name] = installed.BlueprintId;
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Info, null, 29,
                $"Dependency '{installed.BlueprintId.FullName}' is already installed and satisfies " +
                $"{string.Join(", ", ranges.Select(r => $"'{r.FullName}'"))}; keeping it " +
                $"(catalog resolution picked '{resolvedId.FullName}')."));
            _logger.LogInformation(
                "Keeping newer installed dependency {InstalledId} on tenant {TenantId} (resolved {ResolvedId})",
                installed.BlueprintId, tenantId, resolvedId);
        }

        return kept;
    }

    /// <summary>
    ///     AB#6672: refuses a blueprint whose CK model dependency range excludes the version the tenant runs. The floor
    ///     of a range is a minimum, never a target: a newer installed version INSIDE the range is kept untouched by the
    ///     install step (no seed re-import, no downgrade), a version BELOW the floor is installed, but a version
    ///     outside the range (above its upper bound, e.g. System 3.0.0 against <c>[2.4,3.0)</c>) cannot satisfy the
    ///     blueprint — the dependent models would not resolve — and the embedded-import guard would otherwise keep it
    ///     silently. The check runs before any CK model is installed, so nothing is half-installed.
    /// </summary>
    private async Task AddOutOfRangeInstalledCkModelErrorsAsync(string tenantId, BlueprintId blueprintId,
        IEnumerable<CkModelIdVersionRange> ckDependencies, OperationResult operationResult,
        CancellationToken cancellationToken)
    {
        var dependencies = ckDependencies.ToList();
        if (dependencies.Count == 0)
        {
            return;
        }

        var installed = await _runtimeRepositoryProvider.GetSchemaVersionsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        foreach (var dependency in dependencies)
        {
            if (!installed.TryGetValue(dependency.Name, out var installedVersionText))
            {
                continue;
            }

            CkVersion installedVersion;
            try
            {
                installedVersion = new CkVersion(installedVersionText);
            }
            catch (ArgumentException)
            {
                continue;
            }

            var installedId = new CkModelId(dependency.Name, installedVersion.ToString()!);
            var floor = dependency.ModelVersionRange.MinVersion;
            var belowFloor = floor != null && installedVersion.CompareTo(floor.Value) < 0;
            if (belowFloor || dependency.IsSatisfiedBy(installedId))
            {
                continue;
            }

            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error, null, 53,
                $"Blueprint '{blueprintId.FullName}' requires CK model '{dependency.FullName}', but tenant " +
                $"'{tenantId}' runs '{installedId.FullName}', which is outside the declared range. Refusing to " +
                "downgrade an installed CK model; nothing was installed. Update the blueprint to a version that " +
                "supports the installed model, or move the tenant back into the range explicitly."));
        }
    }

    private sealed record CkUpgradeGuardOutcome(
        IReadOnlyList<string> UpdateSet,
        IReadOnlyList<BlueprintCkUpgradeBlocker> Blockers);

    /// <summary>
    /// AB#6871: reduces the CK dependencies of a blueprint to the models the install step really installs or raises
    /// (the same rule as <c>EnsureCkModelInstalledAsync</c>: not installed, or installed below the floor - a
    /// satisfying-or-newer installed version is kept) and asks the host's <see cref="IBlueprintCkUpgradeGuard"/> to
    /// judge that set as one. Read-only. A failure propagates (the caller fails closed).
    /// </summary>
    private async Task<CkUpgradeGuardOutcome> EvaluateCkUpgradeGuardAsync(string tenantId,
        IEnumerable<CkModelIdVersionRange> ckDependencies, CancellationToken cancellationToken)
    {
        var guard = _ckUpgradeGuard;
        if (guard == null)
        {
            return new CkUpgradeGuardOutcome([], []);
        }

        var dependencies = ckDependencies.ToList();
        if (dependencies.Count == 0)
        {
            return new CkUpgradeGuardOutcome([], []);
        }

        var installed = await _runtimeRepositoryProvider.GetSchemaVersionsAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);

        var updateSet = new List<CkModelId>();
        foreach (var dependency in dependencies)
        {
            var floor = dependency.ModelVersionRange.MinVersion;
            if (floor == null)
            {
                continue;
            }

            if (installed.TryGetValue(dependency.Name, out var installedText)
                && TryParseVersion(installedText, out var installedVersion)
                && installedVersion.CompareTo(floor.Value) >= 0)
            {
                continue;
            }

            updateSet.Add(new CkModelId(dependency.Name, floor.Value.ToString()!));
        }

        if (updateSet.Count == 0)
        {
            return new CkUpgradeGuardOutcome([], []);
        }

        var blockers = await guard.EvaluateAsync(tenantId, updateSet, cancellationToken).ConfigureAwait(false);
        return new CkUpgradeGuardOutcome(updateSet.Select(m => m.FullName).ToList(), blockers);
    }

    private static bool TryParseVersion(string text, out CkVersion version)
    {
        try
        {
            version = new CkVersion(text);
            return true;
        }
        catch (ArgumentException)
        {
            version = default;
            return false;
        }
    }

    private static string DescribeRefusal(BlueprintId blueprintId, CkUpgradeGuardOutcome outcome)
    {
        var dependents = outcome.Blockers.Select(b => b.Dependent).Distinct(StringComparer.Ordinal).ToList();
        return $"Blueprint '{blueprintId.FullName}' would install {string.Join(", ", outcome.UpdateSet)}, which " +
               $"would break {dependents.Count} installed model(s): " +
               $"{string.Join("; ", outcome.Blockers.Select(b => b.Message))}. Nothing was changed. Update the " +
               "dependent models first, or repeat the request with ForceBreakingUpdate to proceed anyway.";
    }

    private async Task NotifyApplyFailedAsync(
        string tenantId,
        BlueprintId blueprintId,
        OperationResult operationResult,
        Guid correlationId)
    {
        var errorMessage = string.Join("; ", operationResult.Messages
            .Where(m => m.MessageLevel == MessageLevel.Error)
            .Select(m => m.MessageText));

        try
        {
            await _notifications.NotifyOperationFailedAsync(
                new BlueprintOperationFailedNotification(
                    tenantId,
                    blueprintId,
                    Operation: "Apply",
                    ErrorMessage: errorMessage,
                    correlationId,
                    DateTime.UtcNow),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception notifyEx)
        {
            _logger.LogWarning(notifyEx, "Failed to publish BlueprintOperationFailed notification");
        }
    }

    /// <summary>
    /// Runs <see cref="IBlueprintDraftValidator" /> over the catalog blueprint <paramref name="blueprintId" />
    /// with the CK catalog check. Install-blocking findings (<see cref="BlueprintDraftValidationCodes.InstallBlockingCodes" />)
    /// stay errors; everything else is added as a warning with the same code. Read-only.
    /// </summary>
    private async Task AddDraftValidationFindingsAsync(BlueprintId blueprintId, OperationResult operationResult,
        CancellationToken cancellationToken)
    {
        if (_draftValidator == null)
        {
            return;
        }

        var validation = await _draftValidator.ValidateAsync(
                new CatalogBlueprintFileSource(_blueprintCatalogManager, blueprintId),
                new BlueprintValidationOptions { CkModelCatalogs = [] },
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var finding in validation.Findings)
        {
            var blocking = finding.MessageLevel is MessageLevel.Error or MessageLevel.FatalError
                           && BlueprintDraftValidationCodes.InstallBlockingCodes.Contains(finding.MessageNumber);
            if (blocking || finding.MessageLevel is MessageLevel.Info or MessageLevel.Warning)
            {
                if (finding.MessageNumber != BlueprintDraftValidationCodes.CkModelDependenciesNotChecked)
                {
                    operationResult.AddMessage(finding);
                }

                continue;
            }

            operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, finding.Location,
                finding.MessageNumber, finding.MessageText, finding.Parameters));
        }
    }

    /// <inheritdoc />
    public async Task<BlueprintValidationResult> ValidateBlueprintAsync(
        BlueprintId blueprintId,
        CancellationToken cancellationToken = default)
    {
        var operationResult = new OperationResult();
        var missingCkModels = new List<CkModelIdVersionRange>();
        var missingBlueprints = new List<BlueprintIdVersionRange>();
        var missingSeedDataFiles = new List<string>();

        try
        {
            _logger.LogDebug("Validating blueprint {BlueprintId}", blueprintId);

            // Check if blueprint exists
            var exists = await _blueprintCatalogManager.IsExistingAsync(blueprintId).ConfigureAwait(false);
            if (!exists)
            {
                operationResult.AddMessage(new OperationMessage(
                    MessageLevel.Error,
                    null,
                    40,
                    $"Blueprint '{blueprintId}' not found"));
                return BlueprintValidationResult.Invalid(
                    blueprintId, missingCkModels, missingBlueprints, missingSeedDataFiles, operationResult);
            }

            // Fetch blueprint to inspect its dependencies and seed data
            var blueprint = await _blueprintCatalogManager.GetAsync(blueprintId, operationResult)
                .ConfigureAwait(false);

            // The shared draft validator judges manifest, seed data, Secret seed lint and the CK model
            // dependency ranges against the CK model catalogs - the same checks as octo-bpm validate and
            // POST {tenantId}/v1/blueprints/validate.
            if (_draftValidator != null)
            {
                var validation = await _draftValidator.ValidateAsync(
                        new CatalogBlueprintFileSource(_blueprintCatalogManager, blueprintId),
                        new BlueprintValidationOptions { CkModelCatalogs = [] },
                        cancellationToken)
                    .ConfigureAwait(false);
                validation.CopyTo(operationResult);
                foreach (var finding in validation.Findings)
                {
                    if (finding.MessageNumber == BlueprintDraftValidationCodes.CkModelDependencyNotInCatalogs)
                    {
                        var dependency = (validation.BlueprintMeta ?? blueprint).CkModelDependencies?.FirstOrDefault(d =>
                            finding.Parameters.TryGetValue("modelId", out var name) && d.Name == name);
                        if (dependency != null)
                        {
                            missingCkModels.Add(dependency);
                        }
                    }
                    else if (finding.MessageNumber is BlueprintDraftValidationCodes.SeedDataFileMissing
                             or BlueprintDraftValidationCodes.SeedDataFileOfSeveralMissing
                             && finding.Parameters.TryGetValue("seedDataPath", out var seedPath))
                    {
                        missingSeedDataFiles.Add(BlueprintFileDescription(blueprintId, seedPath));
                    }
                }

                if (!validation.IsValid || missingSeedDataFiles.Count > 0)
                {
                    return BlueprintValidationResult.Invalid(
                        blueprintId, missingCkModels, missingBlueprints, missingSeedDataFiles, operationResult);
                }

                _logger.LogInformation("Blueprint {BlueprintId} is valid", blueprintId);
                return BlueprintValidationResult.Valid(blueprintId, operationResult);
            }

            // Validate every declared seed data file exists. A blueprint may split its seed across
            // several files (AB#4758), and each of them has to be reachable — a partially available
            // seed would provision a partially initialised tenant.
            foreach (var seedDataPath in BlueprintSeedData.ResolvePaths(blueprint))
            {
                var seedStream = await _blueprintCatalogManager
                    .TryOpenBlueprintFileAsync(blueprintId, seedDataPath)
                    .ConfigureAwait(false);

                if (seedStream == null)
                {
                    missingSeedDataFiles.Add(BlueprintFileDescription(blueprintId, seedDataPath));
                }
                else
                {
                    seedStream.Dispose();
                }
            }

            if (missingCkModels.Count > 0 || missingBlueprints.Count > 0 || missingSeedDataFiles.Count > 0 || operationResult.HasErrors)
            {
                return BlueprintValidationResult.Invalid(
                    blueprintId, missingCkModels, missingBlueprints, missingSeedDataFiles, operationResult);
            }

            _logger.LogInformation("Blueprint {BlueprintId} is valid", blueprintId);
            return BlueprintValidationResult.Valid(blueprintId, operationResult);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error validating blueprint {BlueprintId}", blueprintId);

            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error,
                null,
                41,
                $"Failed to validate blueprint: {ex.Message}"));

            return BlueprintValidationResult.Invalid(
                blueprintId, missingCkModels, missingBlueprints, missingSeedDataFiles, operationResult);
        }
    }

    /// <inheritdoc />
    public async Task<BlueprintListResult> ListBlueprintsAsync(
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        return await _blueprintCatalogManager.ListAsync(skip, take).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<BlueprintSearchResult> SearchBlueprintsAsync(
        string searchTerm,
        int skip = 0,
        int take = 100,
        CancellationToken cancellationToken = default)
    {
        return await _blueprintCatalogManager.SearchAsync(searchTerm, skip, take).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<BlueprintUpdateInfo?> GetUpdateInfoAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        return GetUpdateInfoAsync(tenantId, blueprintName: null, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BlueprintUpdateInfo?> GetUpdateInfoAsync(
        string tenantId,
        string? blueprintName,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting update info for blueprint {BlueprintName} of tenant {TenantId}",
            blueprintName ?? "(last applied)", tenantId);

        // 1. Get the version of that blueprint currently in effect on the tenant. Without a
        //    name this falls back to whatever was applied last, which is only meaningful on
        //    a single-blueprint tenant.
        var resolveByName = !string.IsNullOrWhiteSpace(blueprintName);
        var currentInfo = resolveByName
            ? await _blueprintHistory
                // The bang is needed because the null-state narrowing of IsNullOrWhiteSpace does not
                // flow through the resolveByName bool.
                .GetCurrentByBlueprintNameAsync(tenantId, blueprintName!, cancellationToken)
                .ConfigureAwait(false)
            : await _blueprintHistory.GetCurrentAsync(tenantId, cancellationToken)
                .ConfigureAwait(false);

        if (currentInfo == null)
        {
            _logger.LogDebug("Blueprint {BlueprintName} is not applied to tenant {TenantId}",
                blueprintName ?? "(any)", tenantId);
            return null;
        }

        // 2. Find available versions in catalog
        var resolvedName = currentInfo.BlueprintId.Name;
        //    Unpaged per-name lookup (AB#5650): a fixed ListAsync(0, 1000) window silently dropped
        //    versions beyond it once the merged catalogs grew.
        var catalogVersions = await _blueprintCatalogManager
            .ListVersionsAsync(resolvedName, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        var availableVersions = catalogVersions
            .Where(item => item.BlueprintId.Version.CompareTo(currentInfo.BlueprintId.Version) > 0)
            .Select(item => item.BlueprintId)
            .OrderBy(id => id.Version)
            .ToList();

        if (availableVersions.Count == 0)
        {
            _logger.LogDebug("No updates available for blueprint {BlueprintId}", currentInfo.BlueprintId);
            return new BlueprintUpdateInfo
            {
                CurrentVersion = currentInfo.BlueprintId,
                AvailableVersions = [],
                RecommendedVersion = null,
                HasMigrationPath = false
            };
        }

        // 3. Check for migration scripts
        var recommendedVersion = availableVersions.LastOrDefault();
        var availableMigrations = new List<string>();
        var hasMigrationPath = false;

        if (recommendedVersion != null)
        {
            try
            {
                var operationResult = new OperationResult();
                var targetBlueprint = await _blueprintCatalogManager
                    .GetAsync(recommendedVersion, operationResult)
                    .ConfigureAwait(false);

                var migrations = targetBlueprint.Migrations ?? [];

                // Check if there's a migration from current version
                hasMigrationPath = migrations.Any(
                    m => m.FromVersion == currentInfo.BlueprintId.Version.ToString());

                availableMigrations = migrations
                    .Select(m => m.FromVersion)
                    .ToList();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not check migration paths for {BlueprintId}", recommendedVersion);
            }
        }

        return new BlueprintUpdateInfo
        {
            CurrentVersion = currentInfo.BlueprintId,
            AvailableVersions = availableVersions,
            RecommendedVersion = recommendedVersion,
            HasMigrationPath = hasMigrationPath,
            AvailableMigrations = availableMigrations
        };
    }

    /// <inheritdoc />
    public Task<BlueprintUpdatePreview> PreviewUpdateAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintUpdateMode updateMode = BlueprintUpdateMode.Merge,
        CancellationToken cancellationToken = default) =>
        PreviewUpdateAsync(tenantId, targetVersion, updateMode, new BlueprintUpdateOptions(), cancellationToken);

    /// <inheritdoc />
    public async Task<BlueprintUpdatePreview> PreviewUpdateAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintUpdateMode updateMode,
        BlueprintUpdateOptions options,
        CancellationToken cancellationToken)
    {
        var plan = new UpdatePlan();
        var preview = await PreviewUpdateCoreAsync(tenantId, targetVersion, updateMode, plan, cancellationToken)
            .ConfigureAwait(false);
        await PlanUpdateSnapshotAsync(tenantId, targetVersion, updateMode, options, plan, preview,
            cancellationToken).ConfigureAwait(false);
        return preview;
    }

    private async Task<BlueprintUpdatePreview> PreviewUpdateCoreAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintUpdateMode updateMode,
        UpdatePlan plan,
        CancellationToken cancellationToken)
    {
        _logger.LogDebug("Previewing update for tenant {TenantId} to version {TargetVersion} with mode {UpdateMode}",
            tenantId, targetVersion, updateMode);

        var preview = new BlueprintUpdatePreview();

        // 1. Get the version of *this* blueprint currently in effect. A tenant can host
        //    several blueprints; the name-less lookup would answer with whichever one was
        //    applied last and make the migration lookup below miss (AB#4832).
        var currentInfo = await _blueprintHistory
            .GetCurrentByBlueprintNameAsync(tenantId, targetVersion.Name, cancellationToken)
            .ConfigureAwait(false);
        plan.PreviousVersion = currentInfo?.BlueprintId;

        if (currentInfo == null)
        {
            // AB#8256: no installation of this blueprint - the tenant may still hold its entities (manual imports,
            // an older install without a record). The preview diffs the seed against the tenant by well-known name /
            // rtId like for an installed blueprint (adoption), instead of a placeholder.
            preview.Warnings.Add(
                $"Blueprint '{targetVersion.Name}' is not installed on the tenant: the seed is compared with the tenant's " +
                "entities by well-known name and rtId (adoption). InstallBlueprint applies exactly these adds and updates " +
                "and records the installation; entities the seed does not contain are left alone.");

            if (updateMode == BlueprintUpdateMode.Migration)
            {
                // AB#6871: a first-time application installs the CK floors of the blueprint like an update does.
                await AddCkUpgradeGuardToPreviewAsync(tenantId, targetVersion, null, preview, cancellationToken)
                    .ConfigureAwait(false);

                // Nothing to migrate from: a migration script is defined per source version.
                preview.Conflicts.Add(MissingMigrationScriptConflict(
                    targetVersion, currentVersion: null, targetBlueprintMigrations: null));
                return preview;
            }
        }

        // 2. Validate target version exists
        var targetExists = await _blueprintCatalogManager.IsExistingAsync(targetVersion)
            .ConfigureAwait(false);

        if (!targetExists)
        {
            preview.Conflicts.Add(new BlueprintUpdateConflict
            {
                EntityId = "",
                Description = $"Target blueprint version {targetVersion} not found",
                ConflictType = ConflictType.MissingDependency,
                SuggestedResolution = ConflictResolution.Skip
            });
            return preview;
        }

        // 3. Fetch target blueprint
        var operationResult = new OperationResult();
        var targetBlueprint = await _blueprintCatalogManager
            .GetAsync(targetVersion, operationResult)
            .ConfigureAwait(false);

        if (operationResult.HasErrors)
        {
            foreach (var error in operationResult.Messages.Where(m => m.MessageLevel == MessageLevel.Error))
            {
                preview.Conflicts.Add(new BlueprintUpdateConflict
                {
                    EntityId = "",
                    Description = error.MessageText,
                    ConflictType = ConflictType.MissingDependency,
                    SuggestedResolution = ConflictResolution.Skip
                });
            }
            return preview;
        }

        plan.TargetBlueprint = targetBlueprint;

        // 3b. AB#6871: tenant upgrade guard - which installed models would the CK models of the target break?
        //     Read-only; reported for every mode, enforced only by ApplyUpdateAsync.
        await AddCkUpgradeGuardToPreviewAsync(tenantId, targetVersion, targetBlueprint, preview, cancellationToken)
            .ConfigureAwait(false);

        // 4. Check for migration path if using Migration mode
        if (updateMode == BlueprintUpdateMode.Migration)
        {
            var migrationRef = (targetBlueprint.Migrations ?? [])
                .FirstOrDefault(m => m.FromVersion == currentInfo!.BlueprintId.Version.ToString());

            if (migrationRef == null)
            {
                // Blocking, not a warning: the caller explicitly asked for Migration mode, and
                // silently degrading to Merge is what made this failure invisible (AB#4832).
                preview.Conflicts.Add(MissingMigrationScriptConflict(
                    targetVersion, currentInfo!.BlueprintId, targetBlueprint.Migrations));
            }
            else
            {
                // Load and validate migration
                try
                {
                    using var migrationStream = await _blueprintCatalogManager
                        .OpenBlueprintFileAsync(targetVersion, migrationRef.ScriptPath,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    var migration = await _migrationParser.ParseAsync(
                            migrationStream,
                            BlueprintFileDescription(targetVersion, migrationRef.ScriptPath),
                            cancellationToken)
                        .ConfigureAwait(false);

                    var validationResult = await _migrationExecutor.ValidateAsync(
                        tenantId, migration, cancellationToken)
                        .ConfigureAwait(false);

                    if (!validationResult.IsValid)
                    {
                        foreach (var error in validationResult.Errors)
                        {
                            preview.Conflicts.Add(new BlueprintUpdateConflict
                            {
                                EntityId = error.StepId ?? "",
                                Description = error.Message,
                                ConflictType = ConflictType.MissingDependency,
                                SuggestedResolution = ConflictResolution.Skip
                            });
                        }
                    }

                    foreach (var warning in validationResult.Warnings)
                    {
                        preview.Warnings.Add(warning.Message);
                    }

                    // Count operations from migration
                    preview.EntitiesToAdd = migration.Steps.Count(s => s.Action == MigrationActionType.Add);
                    preview.EntitiesToUpdate = migration.Steps.Count(s => s.Action == MigrationActionType.Update || s.Action == MigrationActionType.Transform);
                    preview.EntitiesToDelete = migration.Steps.Count(s => s.Action == MigrationActionType.Delete);
                }
                catch (Exception ex)
                {
                    preview.Warnings.Add($"Could not analyze migration script: {ex.Message}");
                }
            }
        }
        else
        {
            // Real diff: compare seed entities to tenant entities tagged with this
            // blueprint's source. Modes affect interpretation, not the diff itself.
            var diff = await ComputeUpdateDiffAsync(
                tenantId, targetVersion, targetBlueprint, updateMode, currentInfo?.BlueprintId, cancellationToken)
                .ConfigureAwait(false);

            plan.Diff = diff;
            if (diff.IsStreamDataModelSkipped)
            {
                preview.Warnings.Add(BlueprintStreamDataGate.ModelSkippedWarning(tenantId));
            }

            if (diff.SkippedStreamDataArchives.Count > 0)
            {
                preview.Warnings.Add(BlueprintArchiveActivator.NotImportedWarning(
                    tenantId, diff.SkippedStreamDataArchives, "will not be imported"));
            }

            preview.EntitiesToAdd = diff.ToAdd;
            preview.TenantOwnedSkipped.AddRange(diff.TenantOwnedSkipped);
            preview.TenantOwnedStaysDeleted.AddRange(diff.TenantOwnedStaysDeleted);
            preview.TenantOwnedRefreshed.AddRange(diff.TenantOwnedRefreshed);
            preview.TenantOwnedUpdateAvailable.AddRange(diff.TenantOwnedUpdateAvailable);
            if (diff.TenantOwnedSkipped.Count > 0 || diff.TenantOwnedStaysDeleted.Count > 0 ||
                diff.TenantOwnedRefreshed.Count > 0)
            {
                preview.Warnings.Add(
                    $"{diff.TenantOwnedSkipped.Count} tenant-owned seed entities (rtBlueprintLocked=false) are left untouched " +
                    $"({diff.TenantOwnedUpdateAvailable.Count} of them edited by the tenant although the seed changed), " +
                    $"{diff.TenantOwnedRefreshed.Count} unedited receive the new seed content, " +
                    $"{diff.TenantOwnedStaysDeleted.Count} deleted by the tenant stay deleted " +
                    "(see TenantOwnedSkipped, TenantOwnedUpdateAvailable, TenantOwnedRefreshed, TenantOwnedStaysDeleted)");
            }
            preview.EntitiesToDelete = diff.ToDelete;
            preview.Warnings.AddRange(diff.Warnings);
            preview.BlankedAttributes.AddRange(diff.Blanked);
            if (diff.Blanked.Count > 0)
            {
                preview.Warnings.Add(
                    $"{diff.Blanked.Count} attribute(s) hold values the seed would blank (see BlankedAttributes); the update keeps them unless blanking is confirmed explicitly");
            }

            // Safe adds only - it never touches an existing entity, so there is nothing to
            // report as updated, unchanged or changed. The counts describe what the apply
            // would do in the requested mode, not what the seed differs in.
            if (updateMode != BlueprintUpdateMode.Safe)
            {
                preview.EntitiesToUpdate = diff.ToUpdate;
                preview.EntitiesUnchanged = diff.Unchanged;
                preview.Changes.AddRange(diff.ChangedEntities);
                if (diff.ChangedEntities.Count > 0)
                {
                    preview.Warnings.Add(
                        $"{diff.ChangedEntities.Count} blueprint-managed entities carry attribute changes (see Changes); {diff.Unchanged} are re-applied unchanged");
                }
            }
            foreach (var conflict in diff.Conflicts)
            {
                preview.Conflicts.Add(conflict);
            }

            if (updateMode == BlueprintUpdateMode.Safe)
            {
                preview.Warnings.Add(
                    "Safe mode: only new entities will be added; existing entities are skipped");
            }
            else if (updateMode == BlueprintUpdateMode.Merge)
            {
                preview.Warnings.Add(
                    "Merge mode: locked entities (rtBlueprintLocked=true) will be updated; unlocked entities are skipped");
            }
            else if (updateMode == BlueprintUpdateMode.Full)
            {
                preview.Warnings.Add(
                    "Full mode: locked entities updated; locked entities no longer in seed will be deleted");
            }
        }

        return preview;
    }

    /// <summary>
    /// AB#6871: fills the CK update set and the blockers of a preview. A failure of the guard does not fail the
    /// preview (old clients keep working): it is reported in <see cref="BlueprintUpdatePreview.CkUpgradeGuardError"/>
    /// and an enforcing apply fails closed on it.
    /// </summary>
    private async Task AddCkUpgradeGuardToPreviewAsync(string tenantId, BlueprintId targetVersion,
        BlueprintMetaRootDto? targetBlueprint, BlueprintUpdatePreview preview, CancellationToken cancellationToken)
    {
        if (_ckUpgradeGuard == null)
        {
            return;
        }

        try
        {
            if (targetBlueprint == null)
            {
                var lookup = new OperationResult();
                targetBlueprint = await _blueprintCatalogManager.GetAsync(targetVersion, lookup).ConfigureAwait(false);
                if (lookup.HasErrors || targetBlueprint == null)
                {
                    return;
                }
            }

            // AB#7991: with stream data off the service-managed System.StreamData model is not part of the apply.
            var guardDependencies = targetBlueprint.CkModelDependencies ?? [];
            if (guardDependencies.Any(d => BlueprintStreamDataGate.IsStreamDataModel(d.Name))
                && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                guardDependencies = BlueprintStreamDataGate.WithoutStreamDataModel(guardDependencies);
            }

            var outcome = await EvaluateCkUpgradeGuardAsync(tenantId, guardDependencies,
                cancellationToken).ConfigureAwait(false);
            preview.CkUpdateSet.AddRange(outcome.UpdateSet);
            preview.CkUpgradeBlockers.AddRange(outcome.Blockers);
            if (outcome.Blockers.Count > 0)
            {
                preview.Warnings.Add(
                    $"CK upgrade guard: the CK models of {targetVersion.FullName} would break " +
                    $"{outcome.Blockers.Select(b => b.Dependent).Distinct(StringComparer.Ordinal).Count()} installed " +
                    "model(s) (see CkUpgradeBlockers); the update is refused unless it is forced.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "The CK upgrade guard could not judge the preview of {TargetVersion} for tenant {TenantId}",
                targetVersion, tenantId);
            preview.CkUpgradeGuardError = ex.Message;
            preview.Warnings.Add($"CK upgrade guard unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Renders the operator-facing explanation for "Migration mode was requested, but no
    /// script matches the installed version". Shared by the preview conflict and the
    /// hard failure in <see cref="ApplyUpdateAsync" /> so both say the same thing.
    /// </summary>
    private static string MissingMigrationScriptMessage(
        BlueprintId targetVersion,
        BlueprintId? currentVersion,
        IReadOnlyCollection<BlueprintMigrationReferenceDto>? targetBlueprintMigrations)
    {
        var available = targetBlueprintMigrations is { Count: > 0 }
            ? string.Join(", ", targetBlueprintMigrations.Select(m => m.FromVersion))
            : "(none)";

        var installed = currentVersion?.Version.ToString() ?? "(not installed)";

        return $"Migration mode requested, but '{targetVersion.FullName}' ships no migration "
               + $"script for the installed version '{installed}' of blueprint "
               + $"'{targetVersion.Name}' (available fromVersion values: {available}). Ship a "
               + "migration script for that version, or update with mode Merge or Full.";
    }

    private static BlueprintUpdateConflict MissingMigrationScriptConflict(
        BlueprintId targetVersion,
        BlueprintId? currentVersion,
        IReadOnlyCollection<BlueprintMigrationReferenceDto>? targetBlueprintMigrations)
    {
        return new BlueprintUpdateConflict
        {
            // Deliberately not the empty string: the conflict gate in ApplyUpdateAsync treats a
            // conflict as pre-resolved once ConflictResolutions[EntityId] is anything but Skip,
            // so a blank id could be unblocked by a resolution meant for another conflict.
            EntityId = $"migration:{targetVersion.FullName}",
            Description = MissingMigrationScriptMessage(
                targetVersion, currentVersion, targetBlueprintMigrations),
            ConflictType = ConflictType.MissingMigrationScript,
            SuggestedResolution = ConflictResolution.Skip
        };
    }

    /// <summary>
    /// Compares a target blueprint's seed data to entities currently tagged with
    /// this blueprint's source on the tenant. Used by both PreviewUpdateAsync and
    /// (eventually) the mode-specific apply paths in Phase 2c.
    /// </summary>
    private async Task<BlueprintUpdateDiff> ComputeUpdateDiffAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintMetaRootDto targetBlueprint,
        BlueprintUpdateMode updateMode,
        BlueprintId? previousVersion,
        CancellationToken cancellationToken)
    {
        var diff = new BlueprintUpdateDiff();

        var seedDataPaths = BlueprintSeedData.ResolvePaths(targetBlueprint);
        if (seedDataPaths.Count == 0)
        {
            diff.Warnings.Add("Target blueprint has no seed data; nothing to compare");
            return diff;
        }

        var opResult = new OperationResult();
        var variables = await _variableProvider.GetVariablesAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        var seedRoot = await LoadAndTagSeedAsync(targetVersion, seedDataPaths, variables, opResult,
                loadedFiles: null, cancellationToken)
            .ConfigureAwait(false);

        // AB#6383: the seed of the version in effect before this update tells a tenant-owned entity
        // the tenant deleted (key was in it) from one that is new (key was not). Read lazily - only
        // when a tenant-owned seed entity is absent from the tenant.
        var previousSeed = PreviousSeedKeys.For(previousVersion,
            () => LoadPreviousSeedKeysAsync(previousVersion!, variables, cancellationToken));
        var unavailableTenantOwned = new List<string>();

        if (seedRoot == null)
        {
            // The missing-file case of the single-file form is a warning, everything else an error.
            // The diff degrades to "nothing to compare" either way, so surface both.
            diff.Warnings.AddRange(opResult.Messages
                .Where(m => m.MessageLevel is MessageLevel.Error or MessageLevel.Warning)
                .Select(m => m.MessageText));
            return diff;
        }

        var repository = await _runtimeRepositoryProvider
            .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            diff.Warnings.Add("Tenant repository not available; returning seed-only counts");
            diff.ToAdd = seedRoot.Entities.Count;
            return diff;
        }

        var session = await repository.GetSessionAsync().ConfigureAwait(false);

        // AB#8256: no version of this blueprint is in effect (not installed). Its install upserts every seed entity
        // by rtId, whatever the tenant entity's source, so the diff matches the seed against every tenant entity of
        // the type (adoption) instead of only the ones carrying this blueprint's source.
        var adoption = previousVersion == null;
        var adoptedCount = 0;
        var adoptedFromOtherBlueprints = new List<string>();
        var wellKnownNameClashes = new List<string>();
        var seedIdentities = new SeedIdentities(seedRoot.Entities, (a, b) => ShareACollection(tenantId, a, b));

        // Stream data off: the archives can not be imported. They leave the seed before the comparison, because a tenant
        // that never had stream data does not know their types and they would end up in no bucket at all. The seed
        // identities above keep them, so an archive the tenant still holds is no orphan.
        var ckDependencies = targetBlueprint.CkModelDependencies ?? [];
        var seedTypes = seedRoot.Entities.GroupBy(e => e.CkTypeId).ToList();
        if (BlueprintStreamDataGate.ContainsStreamData(ckDependencies, seedRoot.Entities)
            && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
        {
            diff.IsStreamDataOff = true;
            diff.IsStreamDataModelSkipped = BlueprintStreamDataGate.ContainsStreamData(ckDependencies, []);
            diff.SkippedStreamDataArchives.AddRange(
                BlueprintStreamDataGate.RemoveStreamDataEntities(seedRoot.Entities, targetVersion));
        }

        var orphans = new HashSet<(RtCkId<CkTypeId>, OctoObjectId)>();

        foreach (var typeGroup in seedTypes)
        {
            var ckTypeId = typeGroup.Key;
            var isLeftOut = diff.IsStreamDataOff && BlueprintStreamDataGate.IsStreamDataModel(ckTypeId.ModelId);
            var seedEntitiesOfType = isLeftOut ? [] : typeGroup.ToList();

            // Needed by the attribute comparison below; null when the cache does not know the
            // type (the import would fail on it anyway, and the compare then over-reports).
            _ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var ckTypeGraph);
            if (isLeftOut && ckTypeGraph == null)
            {
                continue; // never had stream data: nothing is stored under this type
            }

            List<RtEntity> tenantEntities;
            HashSet<OctoObjectId> outsideOfType;
            try
            {
                (tenantEntities, outsideOfType) = await ReadStoredEntitiesAsync(repository, session, tenantId, ckTypeId,
                    seedEntitiesOfType).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                diff.Warnings.Add(
                    $"Could not query tenant entities for type {ckTypeId}: {ex.Message}");
                diff.ToAdd += seedEntitiesOfType.Count;
                continue;
            }

            // The tenant-owned check needs every entity, whatever its source (the user may have created or adopted it).
            var tenantAnyByKey = IndexByKey(tenantEntities, ckTypeId, seedIdentities);
            var tenantOfBlueprint = tenantEntities
                .Where(t => t.GetAttributeStringValueOrDefault("RtBlueprintSource") is { } source
                            && IsSameBlueprintName(source, targetVersion))
                .ToList();
            var tenantOfBlueprintByKey = IndexByKey(tenantOfBlueprint, ckTypeId, seedIdentities);
            foreach (var seed in seedEntitiesOfType)
            {
                if (!seed.RtId.Equals(OctoObjectId.Empty)
                    && tenantAnyByKey.TryGetValue(seed.RtId.ToString(), out var sameId) && !IsStoredAs(sameId, ckTypeId))
                {
                    diff.TypeChanges.Add((seed, sameId.CkTypeId!));
                }
            }

            foreach (var seed in seedEntitiesOfType)
            {
                var key = seed.RtWellKnownName
                    ?? (seed.RtId.Equals(OctoObjectId.Empty) ? null : seed.RtId.ToString());
                if (string.IsNullOrEmpty(key))
                {
                    // Cannot match without an identity key — treat as new.
                    diff.ToAdd++;
                    diff.EntitiesToAdd.Add(seed);
                    continue;
                }

                // AB#6383: the seed flag decides - the tenant's stored stamp is irrelevant.
                if (IsTenantOwnedSeed(seed))
                {
                    var held = FindTenantEntity(tenantAnyByKey, key!, seed);
                    if (held != null)
                    {
                        var heldSource = held.GetAttributeStringValueOrDefault("RtBlueprintSource");
                        var outcome = await ClassifyHeldTenantOwnedAsync(tenantId, ckTypeGraph, ckTypeId, key!, seed,
                                held, targetVersion, previousSeed)
                            .ConfigureAwait(false);

                        // AB#8778: an unedited entity receives the new seed content - in the modes that
                        // update (Safe only adds). The import writes it like a locked entity; the seed
                        // keeps rtBlueprintLocked: false, so it stays tenant-owned.
                        if (outcome == TenantOwnedOutcome.Refresh && updateMode != BlueprintUpdateMode.Safe)
                        {
                            diff.TenantOwnedRefreshed.Add(ToTenantOwnedEntity(key!, ckTypeId, held));
                            diff.EntitiesToUpdate.Add(seed);
                            diff.ToUpdate++;
                            var blankedOnRefresh = AddBlankingFindings(diff, seed, held, ckTypeId, ckTypeGraph!);
                            diff.ChangedEntities.Add(new BlueprintEntityChange
                            {
                                EntityId = held.RtId.ToString() ?? string.Empty,
                                EntityWellKnownName = held.RtWellKnownName,
                                EntityDisplayName = held.RtDisplayName,
                                EntityCkTypeId = ckTypeId.ToString(),
                                // Listed in TenantOwnedRefreshed as well; Note stays reserved for "not comparable".
                                // Blanked attributes are reported as summaries only (AB#6315), as for locked entities.
                                Attributes = CompareWithTenant(tenantId, seed, held, ckTypeGraph!, blankedOnRefresh)
                            });
                            continue;
                        }

                        diff.TenantOwnedSkipped.Add(ToTenantOwnedEntity(key!, ckTypeId, held));
                        if (outcome == TenantOwnedOutcome.UpdateAvailable)
                        {
                            diff.TenantOwnedUpdateAvailable.Add(ToTenantOwnedEntity(key!, ckTypeId, held));
                        }

                        if (updateMode != BlueprintUpdateMode.Safe &&
                            heldSource != null && IsSameBlueprintName(heldSource, targetVersion))
                        {
                            diff.TenantOwnedStamps.Add((held.CkTypeId ?? ckTypeId, held));
                        }
                        continue;
                    }

                    switch (await previousSeed.ContainsAsync(seed, key!, (a, b) => ShareACollection(tenantId, a, b))
                                .ConfigureAwait(false))
                    {
                        case true:
                            diff.TenantOwnedStaysDeleted.Add(ToTenantOwnedEntity(key!, ckTypeId, null));
                            break;
                        case false:
                            diff.ToAdd++;
                            diff.EntitiesToAdd.Add(seed);
                            break;
                        default:
                            unavailableTenantOwned.Add($"{ckTypeId}/{key}");
                            break;
                    }
                    continue;
                }

                var ofBlueprint = FindTenantEntity(tenantOfBlueprintByKey, key!, seed);
                var tenant = ofBlueprint
                    ?? (adoption ? FindAdoptedEntity(tenantAnyByKey, seed, ckTypeId, wellKnownNameClashes) : null);
                if (tenant != null)
                {
                    if (adoption && !ReferenceEquals(tenant, ofBlueprint))
                    {
                        adoptedCount++;
                        var otherSource = tenant.GetAttributeStringValueOrDefault("RtBlueprintSource");
                        if (!string.IsNullOrEmpty(otherSource))
                        {
                            adoptedFromOtherBlueprints.Add($"{ckTypeId}/{key} ({otherSource})");
                        }
                    }

                    var locked = tenant.GetAttributeValueOrDefault<bool>("RtBlueprintLocked")
                        ?? true;
                    if (locked)
                    {
                        // The apply re-imports every locked entity (upsert), so the import set keeps
                        // all of them. What the preview REPORTS is a different question (AB#5297):
                        // only the entities whose stored attributes the seed would move. Without
                        // this split a target identical to the tenant read "137 updates", and the
                        // three enabled-flag resets hiding among them were invisible.
                        diff.EntitiesToUpdate.Add(seed);

                        // AB#6315: the same guard the apply runs (SeedBlankingDetector), so the
                        // preview announces exactly the attributes the import will keep or blank.
                        var blankedNames = new HashSet<string>(StringComparer.Ordinal);
                        if (ckTypeGraph != null && updateMode != BlueprintUpdateMode.Safe
                            && !outsideOfType.Contains(tenant.RtId)) // the guard of the import does not see it either
                        {
                            foreach (var finding in SeedBlankingDetector.Detect(seed, tenant,
                                         ImportRtModelCommand.SelectGuardedAttributes(ckTypeGraph)))
                            {
                                blankedNames.Add(finding.Attribute.AttributeName);
                                diff.Blanked.Add(new BlueprintBlankedAttribute
                                {
                                    RtId = tenant.RtId.ToString() ?? string.Empty,
                                    CkTypeId = ckTypeId.ToString(),
                                    AttributeName = finding.Attribute.AttributeName,
                                    Reason = finding.Reason.ToString(),
                                    CurrentSummary = SeedBlankingDetector.Summarize(finding.ExistingValue),
                                    IncomingSummary = SeedBlankingDetector.SummarizeIncoming(finding),
                                    AppliedOnUpdate = false
                                });
                            }
                        }

                        var attributeChanges = ckTypeGraph == null
                            ? null
                            : BlueprintEntityComparer.Compare(seed, tenant, ckTypeGraph,
                                v => ImportRtModelCommand.ToTransportValue(_ckCacheService, tenantId, v),
                                enumId => _ckCacheService.TryGetCkEnum(tenantId, enumId, out var e) ? e : null,
                                recordId => _ckCacheService.TryGetRtCkRecord(tenantId, recordId, out var r) ? r : null,
                                blankedNames);

                        if (attributeChanges == null)
                        {
                            // No CK type at hand: cannot compare, so count it as a change rather
                            // than hide it - over-reporting is the acceptable failure direction.
                            // Listed in Changes all the same (with a note instead of attributes),
                            // so every counted update stays identifiable.
                            diff.ToUpdate++;
                            diff.ChangedEntities.Add(new BlueprintEntityChange
                            {
                                EntityId = tenant.RtId.ToString() ?? string.Empty,
                                EntityWellKnownName = tenant.RtWellKnownName,
                                EntityDisplayName = tenant.RtDisplayName,
                                EntityCkTypeId = ckTypeId.ToString(),
                                Note = "CK type not cached; could not compare attributes - reported as an update"
                            });
                        }
                        else if (attributeChanges.Count > 0 || DescribeNewIdentity(seed, tenant) != null)
                        {
                            diff.ToUpdate++;
                            diff.ChangedEntities.Add(new BlueprintEntityChange
                            {
                                EntityId = tenant.RtId.ToString() ?? string.Empty,
                                EntityWellKnownName = tenant.RtWellKnownName,
                                EntityDisplayName = tenant.RtDisplayName,
                                EntityCkTypeId = ckTypeId.ToString(),
                                Attributes = attributeChanges,
                                Note = DescribeNewIdentity(seed, tenant)
                            });
                        }
                        else
                        {
                            diff.Unchanged++;
                        }
                    }
                    else
                    {
                        var entityId = tenant.RtId.ToString() ?? string.Empty;
                        var storedType = (tenant.CkTypeId ?? ckTypeId).ToString();
                        var newIdentity = DescribeNewIdentity(seed, tenant) is { } text ? $" ({text})" : string.Empty;
                        diff.Conflicts.Add(new BlueprintUpdateConflict
                        {
                            EntityId = entityId,
                            EntityWellKnownName = tenant.RtWellKnownName,
                            EntityCkTypeId = storedType,
                            Description = $"Entity '{key}'{newIdentity} is unlocked (rtBlueprintLocked=false); skipping in {updateMode} mode",
                            ConflictType = ConflictType.UserModified,
                            SuggestedResolution = ConflictResolution.Skip
                        });
                        diff.ConflictSeedEntities[SeedIdentity(storedType, entityId)] = seed;
                    }
                }
                else
                {
                    diff.ToAdd++;
                    diff.EntitiesToAdd.Add(seed);
                }
            }

            // AB#8256: no deletions without an installation - entities that carry this blueprint's source anyway (left
            // over from an uninstall that kept the data) are not orphans of a version in effect.
            if (updateMode == BlueprintUpdateMode.Full && !adoption)
            {
                foreach (var tenantEntity in tenantOfBlueprint)
                {
                    // AB#11340: the query of a base type returns the entities of its derived types as well. They are judged
                    // by the whole seed and under the type they are stored with, and only once.
                    var storedType = tenantEntity.CkTypeId ?? ckTypeId;
                    if (seedIdentities.Contains(storedType, tenantEntity) || !orphans.Add((storedType, tenantEntity.RtId)))
                    {
                        continue;
                    }

                    var key = tenantEntity.RtWellKnownName ?? tenantEntity.RtId.ToString() ?? string.Empty;
                    var target = new DeletionTarget(storedType, tenantEntity.RtId, key, tenantEntity.RtWellKnownName);
                    var locked = tenantEntity.GetAttributeValueOrDefault<bool>("RtBlueprintLocked")
                        ?? true;
                    if (locked)
                    {
                        diff.ToDelete++;
                        diff.EntitiesToDelete.Add(target);
                    }
                    else
                    {
                        var entityId = tenantEntity.RtId.ToString() ?? string.Empty;
                        diff.Conflicts.Add(new BlueprintUpdateConflict
                        {
                            EntityId = entityId,
                            EntityWellKnownName = tenantEntity.RtWellKnownName,
                            EntityCkTypeId = storedType.ToString(),
                            Description = $"Entity '{key}' is no longer in seed data but is unlocked; user modifications would block delete",
                            ConflictType = ConflictType.DeleteModified,
                            SuggestedResolution = ConflictResolution.Skip
                        });
                        diff.ConflictDeletionTargets[SeedIdentity(storedType.ToString(), entityId)] = target;
                    }
                }
            }
        }

        if (adoptedCount > 0)
        {
            diff.Warnings.Add(
                $"{adoptedCount} seed entities already exist in the tenant without this blueprint's source and are adopted " +
                "(compared like blueprint-managed entities; the apply re-tags them with this blueprint)");
        }

        if (wellKnownNameClashes.Count > 0)
        {
            diff.Warnings.Add(
                $"{wellKnownNameClashes.Count} seed entities carry a well-known name that a tenant entity with another rtId already " +
                "uses; the install matches by rtId and would create a second entity with that name: " +
                string.Join(", ", wellKnownNameClashes));
        }

        if (adoptedFromOtherBlueprints.Count > 0)
        {
            diff.Warnings.Add(
                $"{adoptedFromOtherBlueprints.Count} of them carry the source of another blueprint and are taken over: " +
                string.Join(", ", adoptedFromOtherBlueprints));
        }

        if (unavailableTenantOwned.Count > 0)
        {
            diff.Warnings.Add(
                $"The seed of the installed version '{previousVersion}' could not be read ({previousSeed.Failure}); " +
                $"{unavailableTenantOwned.Count} tenant-owned seed entities absent from the tenant were not created, " +
                $"because it cannot be told whether the tenant deleted them: {string.Join(", ", unavailableTenantOwned)}");
        }

        return diff;
    }

    private static bool IsSameBlueprintName(string source, BlueprintId target)
    {
        try
        {
            return new BlueprintId(source).Name == target.Name;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// AB#6383: a seed entity with <c>rtBlueprintLocked: false</c> belongs to the tenant after the
    /// first install. Only the seed decides; the stamp the tenant copy carries is irrelevant.
    /// </summary>
    internal static bool IsTenantOwnedSeed(RtEntityTcDto seed)
    {
        var attribute = seed.Attributes.FirstOrDefault(a => a.Id.Equals(RtBlueprintLockedAttrId));
        return attribute?.Value switch
        {
            bool locked => !locked,
            string text => bool.TryParse(text, out var parsed) && !parsed,
            _ => false
        };
    }

    /// <summary>
    /// AB#6315 for a refreshed tenant-owned entity (AB#8778): the attributes the import will keep or blank,
    /// found by the same guard the apply runs.
    /// </summary>
    /// <returns>The names of the blanked attributes, for masking their values in the change list.</returns>
    private static HashSet<string> AddBlankingFindings(BlueprintUpdateDiff diff, RtEntityTcDto seed, RtEntity tenant,
        RtCkId<CkTypeId> ckTypeId, CkTypeGraph ckType)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var finding in SeedBlankingDetector.Detect(seed, tenant,
                     ImportRtModelCommand.SelectGuardedAttributes(ckType)))
        {
            names.Add(finding.Attribute.AttributeName);
            diff.Blanked.Add(new BlueprintBlankedAttribute
            {
                RtId = tenant.RtId.ToString() ?? string.Empty,
                CkTypeId = ckTypeId.ToString(),
                AttributeName = finding.Attribute.AttributeName,
                Reason = finding.Reason.ToString(),
                CurrentSummary = SeedBlankingDetector.Summarize(finding.ExistingValue),
                IncomingSummary = SeedBlankingDetector.SummarizeIncoming(finding),
                AppliedOnUpdate = false
            });
        }

        return names;
    }

    /// <summary>AB#8778: what an update does with a tenant-owned seed entity the tenant holds.</summary>
    internal enum TenantOwnedOutcome
    {
        /// <summary>Nothing to write: up to date, no new seed content, or not comparable.</summary>
        Kept,

        /// <summary>Unedited since the installed version and the seed changed: write the new seed content.</summary>
        Refresh,

        /// <summary>The seed changed, but the tenant edited the entity (or that it did not cannot be proven): keep it.</summary>
        UpdateAvailable
    }

    /// <summary>
    /// AB#8778 (SeedContentHash rule, AB#8450): decides whether a held tenant-owned entity receives
    /// the target seed. The baseline of "unedited" is the content the seed of the installed version
    /// writes; the tenant entity is unedited when it equals that content (same comparison as the
    /// update preview, <see cref="BlueprintEntityComparer" />). No marker is stored on the entity, so
    /// entities seeded before this rule follow it unchanged: unedited exactly when their content equals
    /// the previous seed. Everything that cannot be decided keeps the tenant content.
    /// </summary>
    private async Task<TenantOwnedOutcome> ClassifyHeldTenantOwnedAsync(
        string tenantId,
        CkTypeGraph? ckType,
        RtCkId<CkTypeId> ckTypeId,
        string key,
        RtEntityTcDto seed,
        RtEntity held,
        BlueprintId targetVersion,
        PreviousSeedKeys previousSeed)
    {
        if (ckType == null)
        {
            return TenantOwnedOutcome.Kept; // not comparable: never overwrite
        }

        if (!IsStoredAs(held, ckTypeId))
        {
            return TenantOwnedOutcome.UpdateAvailable; // the seed gives it another type
        }

        try
        {
            if (CompareWithTenant(tenantId, seed, held, ckType).Count == 0)
            {
                return TenantOwnedOutcome.Kept; // already carries the target content
            }

            var previous = await previousSeed.GetAsync(ckTypeId.ToString(), key).ConfigureAwait(false);
            if (previous != null && BlueprintEntityComparer.SeedsEqual(previous, seed, ckType,
                    enumId => _ckCacheService.TryGetCkEnum(tenantId, enumId, out var e) ? e : null,
                    recordId => _ckCacheService.TryGetRtCkRecord(tenantId, recordId, out var r) ? r : null))
            {
                return TenantOwnedOutcome.Kept; // the target version brings no new content for it
            }

            // The import upserts by rtId: a tenant entity found only by its well-known name under another rtId
            // would not be refreshed but duplicated, so it is kept.
            var sameRtId = seed.RtId.Equals(OctoObjectId.Empty) || held.RtId.Equals(seed.RtId);
            // The comparison covers attributes only. A seed that declares associations would make the import write them
            // over the tenant's (e.g. a changed to-one target), so such an entity is never refreshed automatically.
            var declaresAssociations = seed.Associations is { Count: > 0 };
            // A tenant that renamed the entity edited it: the upsert would write the seed's well-known name back.
            var sameName = string.IsNullOrEmpty(seed.RtWellKnownName)
                           || string.Equals(held.RtWellKnownName, seed.RtWellKnownName, StringComparison.Ordinal);
            var heldSource = held.GetAttributeStringValueOrDefault("RtBlueprintSource");
            if (previous != null && sameRtId && sameName && !declaresAssociations
                && heldSource != null && IsSameBlueprintName(heldSource, targetVersion)
                && CompareWithTenant(tenantId, previous, held, ckType).Count == 0)
            {
                return TenantOwnedOutcome.Refresh;
            }

            return TenantOwnedOutcome.UpdateAvailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not compare tenant-owned entity {CkTypeId}/{Key} with its seed", ckTypeId, key);
            return TenantOwnedOutcome.Kept;
        }
    }

    private List<BlueprintAttributeChange> CompareWithTenant(
        string tenantId, RtEntityTcDto seed, RtEntity tenant, CkTypeGraph ckType,
        IReadOnlySet<string>? maskedAttributeNames = null) =>
        BlueprintEntityComparer.Compare(seed, tenant, ckType,
            v => ImportRtModelCommand.ToTransportValue(_ckCacheService, tenantId, v),
            enumId => _ckCacheService.TryGetCkEnum(tenantId, enumId, out var e) ? e : null,
            recordId => _ckCacheService.TryGetRtCkRecord(tenantId, recordId, out var r) ? r : null,
            maskedAttributeNames);

    /// <summary>
    /// The stored entities of a type and its derived types, and those of the whole collection that have the rtId of one of
    /// <paramref name="seeds" />: the import writes by rtId, whatever type the document has.
    /// </summary>
    /// <returns>The entities, and the rtIds of those outside of <paramref name="ckTypeId" />.</returns>
    private async Task<(List<RtEntity> Entities, HashSet<OctoObjectId> OutsideOfType)> ReadStoredEntitiesAsync(
        IRuntimeRepository repository, IOctoSession session, string tenantId, RtCkId<CkTypeId> ckTypeId,
        IEnumerable<RtEntityTcDto> seeds)
    {
        var entities = (await repository.GetRtEntitiesByTypeAsync(session, ckTypeId, RtEntityQueryOptions.Create())
            .ConfigureAwait(false)).Items.ToList();
        var collection = CollectionOf(tenantId, ckTypeId);
        if (collection == null || collection.Equals(ckTypeId))
        {
            return (entities, []);
        }

        var known = entities.Select(e => e.RtId).ToHashSet();
        var missing = seeds.Select(s => s.RtId).Where(id => !id.Equals(OctoObjectId.Empty) && !known.Contains(id)).Distinct()
            .ToList();
        if (missing.Count == 0)
        {
            return (entities, []);
        }

        var others = (await repository.GetRtEntitiesByIdAsync(session, collection, missing, RtEntityQueryOptions.Create())
            .ConfigureAwait(false)).Items.ToList();
        entities.AddRange(others);
        return (entities, others.Select(e => e.RtId).ToHashSet());
    }

    /// <summary>
    /// Stored entities by rtId and by well-known name. A name identifies an entity only within exactly its own type, and only
    /// when no seed entity names its rtId.
    /// </summary>
    private static Dictionary<string, RtEntity> IndexByKey(IEnumerable<RtEntity> tenantEntities, RtCkId<CkTypeId> ckTypeId,
        SeedIdentities seeds)
    {
        var byKey = new Dictionary<string, RtEntity>(StringComparer.Ordinal);
        foreach (var entity in tenantEntities)
        {
            if (!string.IsNullOrEmpty(entity.RtWellKnownName) && IsStoredAs(entity, ckTypeId)
                && !seeds.NamesRtId(ckTypeId, entity.RtId))
            {
                byKey[entity.RtWellKnownName] = entity;
            }

            if (entity.RtId.ToString() is { Length: > 0 } rtId)
            {
                byKey[rtId] = entity;
            }
        }

        return byKey;
    }

    private static bool IsStoredAs(RtEntity entity, RtCkId<CkTypeId> ckTypeId) =>
        entity.CkTypeId == null || entity.CkTypeId.Equals(ckTypeId);

    /// <summary>The new name or type the seed gives a stored entity, or null.</summary>
    private static string? DescribeNewIdentity(RtEntityTcDto seed, RtEntity tenant)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(seed.RtWellKnownName)
            && !string.Equals(seed.RtWellKnownName, tenant.RtWellKnownName, StringComparison.Ordinal))
        {
            parts.Add($"new well-known name '{seed.RtWellKnownName}' instead of '{tenant.RtWellKnownName}'");
        }

        if (!IsStoredAs(tenant, seed.CkTypeId))
        {
            parts.Add($"new type {seed.CkTypeId} instead of {tenant.CkTypeId}");
        }

        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>The type at the root of the collection; null when the CK cache cannot tell.</summary>
    private RtCkId<CkTypeId>? CollectionOf(string tenantId, RtCkId<CkTypeId> type) =>
        _ckCacheService.TryGetRtCkType(tenantId, type, out var graph) && graph != null
            ? (graph.IsCollectionRoot ? graph.CkTypeId : graph.DefiningCollectionRootCkTypeId)?.ToRtCkId()
            : null;

    /// <summary>An rtId is unique within a collection only. What cannot be resolved counts as shared: nothing is deleted.</summary>
    private bool ShareACollection(string tenantId, RtCkId<CkTypeId> a, RtCkId<CkTypeId> b) =>
        a.Equals(b) || CollectionOf(tenantId, a) is not { } x || CollectionOf(tenantId, b) is not { } y || x.Equals(y);

    /// <summary>
    /// Whether a seed still contains a tenant entity. It does when it names the rtId under a type of the same collection (the
    /// import then writes that very document, also when the seed renames the entity or gives it another type), or the well-known
    /// name under exactly the stored type.
    /// </summary>
    private sealed class SeedIdentities(IEnumerable<RtEntityTcDto> seeds,
        Func<RtCkId<CkTypeId>, RtCkId<CkTypeId>, bool> shareACollection)
    {
        private readonly ILookup<OctoObjectId, RtCkId<CkTypeId>> _typesByRtId = seeds
            .Where(s => !s.RtId.Equals(OctoObjectId.Empty)).ToLookup(s => s.RtId, s => s.CkTypeId);

        private readonly HashSet<(RtCkId<CkTypeId>, string)> _names = seeds
            .Where(s => !string.IsNullOrEmpty(s.RtWellKnownName)).Select(s => (s.CkTypeId, s.RtWellKnownName!)).ToHashSet();

        public bool NamesRtId(RtCkId<CkTypeId> storedType, OctoObjectId rtId) =>
            _typesByRtId[rtId].Any(seedType => shareACollection(seedType, storedType));

        public bool Contains(RtCkId<CkTypeId> storedType, RtEntity entity) =>
            NamesRtId(storedType, entity.RtId)
            || (!string.IsNullOrEmpty(entity.RtWellKnownName) && _names.Contains((storedType, entity.RtWellKnownName!)));
    }

    /// <summary>The stored entity a seed entity stands for: by rtId, else by its key.</summary>
    private static RtEntity? FindTenantEntity(
        IReadOnlyDictionary<string, RtEntity> tenantByKey, string key, RtEntityTcDto seed) =>
        !seed.RtId.Equals(OctoObjectId.Empty) && tenantByKey.TryGetValue(seed.RtId.ToString(), out var byId)
            ? byId
            : tenantByKey.GetValueOrDefault(key);

    /// <summary>
    /// AB#8256: the tenant entity a seed entity of a blueprint that is not installed would overwrite. The install upserts by
    /// rtId, so only the rtId identifies it (a tenant entity with the same well-known name but another rtId is not the
    /// same entity - it is recorded in <paramref name="wellKnownNameClashes" />).
    /// </summary>
    private static RtEntity? FindAdoptedEntity(IReadOnlyDictionary<string, RtEntity> tenantByKey, RtEntityTcDto seed,
        RtCkId<CkTypeId> ckTypeId, List<string> wellKnownNameClashes)
    {
        if (!seed.RtId.Equals(OctoObjectId.Empty) && tenantByKey.TryGetValue(seed.RtId.ToString(), out var byId)
            && byId.RtId.Equals(seed.RtId))
        {
            return byId;
        }

        if (!string.IsNullOrEmpty(seed.RtWellKnownName) && tenantByKey.TryGetValue(seed.RtWellKnownName, out var byName))
        {
            wellKnownNameClashes.Add($"{ckTypeId}/{seed.RtWellKnownName} (tenant rtId {byName.RtId})");
        }

        return null;
    }

    private static BlueprintTenantOwnedEntity ToTenantOwnedEntity(
        string key, RtCkId<CkTypeId> ckTypeId, RtEntity? held) => new()
    {
        Key = key,
        CkTypeId = ckTypeId.ToString(),
        EntityId = held?.RtId.ToString(),
        WellKnownName = held?.RtWellKnownName
    };

    private static string SeedIdentity(string ckTypeId, string key) => $"{ckTypeId}|{key}";

    /// <summary>
    /// The seed of the previously installed blueprint version, by identity (CK type + key), read from
    /// the catalog on first use. AB#6383 uses the keys (deleted vs. new), AB#8778 the entities (what the
    /// installed version wrote, the baseline of "unedited"). <c>null</c>: nothing was installed before
    /// (first install - every key is new) or the seed could not be read (see <see cref="Failure" />).
    /// </summary>
    private sealed class PreviousSeedKeys
    {
        private readonly Func<Task<(Dictionary<string, RtEntityTcDto>? Entities, string? Failure)>>? _load;
        private (Dictionary<string, RtEntityTcDto>? Entities, string? Failure)? _loaded;

        private PreviousSeedKeys(Func<Task<(Dictionary<string, RtEntityTcDto>? Entities, string? Failure)>>? load) =>
            _load = load;

        /// <summary>No previous version: every seed key is new.</summary>
        public static PreviousSeedKeys For(
            BlueprintId? previousVersion,
            Func<Task<(Dictionary<string, RtEntityTcDto>? Entities, string? Failure)>> load) =>
            new(previousVersion == null ? null : load);

        public string? Failure => _loaded?.Failure;

        /// <returns><c>true</c>/<c>false</c>, or <c>null</c> when the previous seed cannot be read.</returns>
        public async Task<bool?> ContainsAsync(RtEntityTcDto seed, string key,
            Func<RtCkId<CkTypeId>, RtCkId<CkTypeId>, bool> shareACollection)
        {
            if (_load == null)
            {
                return false;
            }

            _loaded ??= await _load().ConfigureAwait(false);
            return _loaded.Value.Entities is { } entities
                ? entities.ContainsKey(SeedIdentity(seed.CkTypeId.ToString(), key))
                  // The target version may have renamed the entity or given it another type.
                  || (!seed.RtId.Equals(OctoObjectId.Empty) && entities.Values.Any(p =>
                      p.RtId.Equals(seed.RtId) && shareACollection(p.CkTypeId, seed.CkTypeId)))
                : null;
        }

        /// <summary>
        /// AB#8778: the entity as the previous version's seed defined it; <c>null</c> when nothing was
        /// installed before, the seed cannot be read or it did not contain the key.
        /// </summary>
        public async Task<RtEntityTcDto?> GetAsync(string ckTypeId, string key)
        {
            if (_load == null)
            {
                return null;
            }

            _loaded ??= await _load().ConfigureAwait(false);
            return _loaded.Value.Entities?.GetValueOrDefault(SeedIdentity(ckTypeId, key));
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RtEntityTcDto>?> ReadSeedEntitiesAsync(string tenantId, BlueprintId blueprintId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var opResult = new OperationResult();
            var blueprint = await _blueprintCatalogManager.GetAsync(blueprintId, opResult).ConfigureAwait(false);
            if (blueprint == null || opResult.HasErrors)
            {
                return null;
            }

            var paths = BlueprintSeedData.ResolvePaths(blueprint);
            if (paths.Count == 0)
            {
                return [];
            }

            var variables = await _variableProvider.GetVariablesAsync(tenantId, cancellationToken).ConfigureAwait(false);
            var root = await LoadAndTagSeedAsync(blueprintId, paths, variables, opResult, loadedFiles: null,
                    cancellationToken)
                .ConfigureAwait(false);
            return root?.Entities.ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the seed of blueprint {BlueprintId} for tenant {TenantId}",
                blueprintId, tenantId);
            return null;
        }
    }

    /// <summary>
    ///     AB#6550: the blueprints of an install order whose seed the apply imports, with the operation each one is
    ///     judged under. Mirrors the skip rules of the install walk (kept newer dependencies, a dependency installed in
    ///     the same version, the root without <c>force</c> in the same version) and writes nothing.
    /// </summary>
    private async Task<List<(BlueprintMetaRootDto Blueprint, BlueprintSeedGuardOperation Operation)>>
        SelectSeedsToImportAsync(string tenantId, BlueprintId rootId, bool force,
            IEnumerable<BlueprintMetaRootDto> installOrder,
            IReadOnlyDictionary<string, BlueprintId> keptDependencies, CancellationToken cancellationToken)
    {
        var selected = new List<(BlueprintMetaRootDto, BlueprintSeedGuardOperation)>();
        foreach (var blueprint in installOrder)
        {
            var isRoot = blueprint.BlueprintId.Equals(rootId);
            if (!isRoot && keptDependencies.ContainsKey(blueprint.BlueprintId.Name))
            {
                continue;
            }

            var existing = await _installations
                .GetByBlueprintNameAsync(tenantId, blueprint.BlueprintId.Name, cancellationToken)
                .ConfigureAwait(false);
            if (existing != null && existing.BlueprintId.Equals(blueprint.BlueprintId) && !(isRoot && force))
            {
                continue;
            }

            selected.Add((blueprint,
                existing == null ? BlueprintSeedGuardOperation.Install : BlueprintSeedGuardOperation.ReApply));
        }

        return selected;
    }

    /// <summary>
    ///     AB#6550: asks every registered <see cref="IBlueprintSeedGuard" /> about the seed of
    ///     <paramref name="blueprint" />. A refusal becomes error 57, a seed that cannot be loaded or a guard that throws
    ///     error 56: the caller stops before anything is written.
    /// </summary>
    private async Task EvaluateSeedGuardsAsync(string tenantId, BlueprintId requestedId, BlueprintMetaRootDto blueprint,
        BlueprintSeedGuardOperation operation, IReadOnlyDictionary<string, string> variables,
        OperationResult operationResult, CancellationToken cancellationToken)
    {
        var paths = BlueprintSeedData.ResolvePaths(blueprint);
        IReadOnlyList<RtEntityTcDto> entities = [];
        if (paths.Count > 0)
        {
            var loadResult = new OperationResult();
            var root = await LoadAndTagSeedAsync(blueprint.BlueprintId, paths, variables, loadResult,
                    loadedFiles: null, cancellationToken)
                .ConfigureAwait(false);
            if (root == null)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 56,
                    $"The seed guard could not load the seed of blueprint '{blueprint.BlueprintId.FullName}': " +
                    $"{FirstMessage(loadResult) ?? "seed data could not be loaded"}. Nothing was changed."));
                return;
            }

            entities = root.Entities.ToList();
        }

        var context = new BlueprintSeedGuardContext
        {
            TenantId = tenantId,
            RequestedBlueprintId = requestedId,
            BlueprintId = blueprint.BlueprintId,
            Operation = operation,
            Entities = entities
        };

        foreach (var guard in _seedGuards)
        {
            IReadOnlyList<BlueprintSeedGuardRefusal> refusals;
            try
            {
                refusals = await guard.EvaluateAsync(context, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "The seed guard {Guard} could not judge blueprint {BlueprintId} for tenant {TenantId}",
                    guard.GetType().Name, blueprint.BlueprintId, tenantId);
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 56,
                    $"The seed guard could not judge the seed of blueprint '{blueprint.BlueprintId.FullName}'. " +
                    "Nothing was changed."));
                continue;
            }

            foreach (var refusal in refusals)
            {
                _logger.LogWarning(
                    "Blueprint {BlueprintId} refused for tenant {TenantId}: {Reason} on {CkTypeId} '{EntityKey}'",
                    blueprint.BlueprintId, tenantId, refusal.Reason, refusal.CkTypeId, refusal.EntityKey);
                operationResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 57,
                    $"Blueprint '{blueprint.BlueprintId.FullName}' cannot be applied: {refusal.Message} " +
                    $"({refusal.CkTypeId} '{refusal.EntityKey}', {refusal.Reason}). Nothing was changed."));
            }
        }

        // Findings the guards report without refusing: warnings of the operation result (message 58).
        foreach (var warning in context.Warnings)
        {
            operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, null, 58,
                $"Blueprint '{blueprint.BlueprintId.FullName}': {warning.Message} " +
                $"({warning.CkTypeId} '{warning.EntityKey}', {warning.Reason})."));
        }
    }

    private async Task<(Dictionary<string, RtEntityTcDto>? Entities, string? Failure)> LoadPreviousSeedKeysAsync(
        BlueprintId previousVersion,
        IReadOnlyDictionary<string, string> variables,
        CancellationToken cancellationToken)
    {
        try
        {
            var opResult = new OperationResult();
            var previous = await _blueprintCatalogManager.GetAsync(previousVersion, opResult).ConfigureAwait(false);
            if (opResult.HasErrors || previous == null)
            {
                return (null, FirstMessage(opResult) ?? "blueprint version not found in the catalog");
            }

            var keys = new Dictionary<string, RtEntityTcDto>(StringComparer.Ordinal);
            var paths = BlueprintSeedData.ResolvePaths(previous);
            if (paths.Count == 0)
            {
                return (keys, null);
            }

            var root = await LoadAndTagSeedAsync(previousVersion, paths, variables, opResult,
                    loadedFiles: null, cancellationToken)
                .ConfigureAwait(false);
            if (root == null)
            {
                return (null, FirstMessage(opResult) ?? "seed data could not be loaded");
            }

            foreach (var entity in root.Entities)
            {
                var key = entity.RtWellKnownName
                    ?? (entity.RtId.Equals(OctoObjectId.Empty) ? null : entity.RtId.ToString());
                if (!string.IsNullOrEmpty(key))
                {
                    keys[SeedIdentity(entity.CkTypeId.ToString(), key)] = entity;
                }
            }

            return (keys, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the seed of the previous blueprint version {BlueprintId}",
                previousVersion);
            return (null, ex.Message);
        }
    }

    private static string? FirstMessage(OperationResult opResult) =>
        opResult.Messages
            .FirstOrDefault(m => m.MessageLevel is MessageLevel.Error or MessageLevel.Warning)?.MessageText;

    private sealed class BlueprintUpdateDiff
    {
        /// <summary>AB#6383: tenant-owned seed entities the tenant holds; not written.</summary>
        public List<BlueprintTenantOwnedEntity> TenantOwnedSkipped { get; } = [];

        /// <summary>AB#6383: tenant-owned seed entities the tenant deleted; not re-created.</summary>
        public List<BlueprintTenantOwnedEntity> TenantOwnedStaysDeleted { get; } = [];

        /// <summary>AB#8778: unedited tenant-owned entities the update writes with the new seed content.</summary>
        public List<BlueprintTenantOwnedEntity> TenantOwnedRefreshed { get; } = [];

        /// <summary>AB#8778: edited tenant-owned entities with new seed content; kept (also in TenantOwnedSkipped).</summary>
        public List<BlueprintTenantOwnedEntity> TenantOwnedUpdateAvailable { get; } = [];

        /// <summary>
        /// AB#6383: the held tenant-owned entities of this blueprint whose blueprint stamp the apply
        /// refreshes (unlocked, new source and applied-at) - and nothing else.
        /// </summary>
        public List<(RtCkId<CkTypeId> CkTypeId, RtEntity Entity)> TenantOwnedStamps { get; } = [];

        /// <summary>Stream data is switched off on the tenant and the blueprint has a stream-data part, which is left out.</summary>
        public bool IsStreamDataOff { get; set; }

        /// <summary>The blueprint declares the stream-data CK model, which is not installed because stream data is off.</summary>
        public bool IsStreamDataModelSkipped { get; set; }

        /// <summary>The archives of the seed left out because stream data is off; they are in no other bucket.</summary>
        public List<BlueprintArchiveCandidate> SkippedStreamDataArchives { get; } = [];

        public int ToAdd { get; set; }
        public int ToUpdate { get; set; }
        public int Unchanged { get; set; }
        public int ToDelete { get; set; }
        public List<BlueprintEntityChange> ChangedEntities { get; } = [];

        /// <summary>Attributes the seed would blank (AB#6315), found by the shared engine guard.</summary>
        public List<BlueprintBlankedAttribute> Blanked { get; } = [];
        public List<BlueprintUpdateConflict> Conflicts { get; } = [];
        public List<string> Warnings { get; } = [];
        public List<RtEntityTcDto> EntitiesToAdd { get; } = [];
        public List<RtEntityTcDto> EntitiesToUpdate { get; } = [];
        public List<DeletionTarget> EntitiesToDelete { get; } = [];

        /// <summary>Seed entities whose rtId is stored under another type of the collection, with that type.</summary>
        public List<(RtEntityTcDto Seed, RtCkId<CkTypeId> StoredType)> TypeChanges { get; } = [];

        /// <summary>
        /// Seed entity for a UserModified conflict, keyed by the conflict's stored type and
        /// <see cref="BlueprintUpdateConflict.EntityId"/> (an rtId is unique within a collection only). Lets
        /// <c>ApplyConflictOverrides</c> promote a KeepBlueprint resolution
        /// by routing the original seed into <see cref="PromotedConflictUpserts"/>.
        /// </summary>
        public Dictionary<string, RtEntityTcDto> ConflictSeedEntities { get; } =
            new(StringComparer.Ordinal);

        /// <summary>
        /// Deletion target for a DeleteModified conflict, keyed by the conflict's stored type and
        /// <see cref="BlueprintUpdateConflict.EntityId"/>. Used to
        /// resurrect the deletion when a KeepBlueprint resolution is
        /// applied (Full mode only).
        /// </summary>
        public Dictionary<string, DeletionTarget> ConflictDeletionTargets { get; } =
            new(StringComparer.Ordinal);

        /// <summary>
        /// UserModified conflicts promoted via <see cref="ConflictResolution.KeepBlueprint"/>.
        /// Honoured by the apply path regardless of <see cref="BlueprintUpdateMode"/> —
        /// an explicit per-entity override beats the mode default.
        /// </summary>
        public List<RtEntityTcDto> PromotedConflictUpserts { get; } = [];

        /// <summary>
        /// DeleteModified conflicts promoted via <see cref="ConflictResolution.KeepBlueprint"/>.
        /// Only honoured in <see cref="BlueprintUpdateMode.Full"/>.
        /// </summary>
        public List<DeletionTarget> PromotedConflictDeletions { get; } = [];
    }

    private sealed record DeletionTarget(
        RtCkId<CkTypeId> CkTypeId,
        OctoObjectId RtId,
        string Key,
        string? WellKnownName);

    /// <inheritdoc />
    public async Task<BlueprintUpdateResult> ApplyUpdateAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintUpdateMode updateMode = BlueprintUpdateMode.Merge,
        BlueprintUpdateOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new BlueprintUpdateOptions();
        // Every log line of this update (also those of the migration steps and their imports) carries the tenant and the
        // blueprint.
        using var logScope = BeginApplyLogScope(tenantId, targetVersion);

        _logger.LogInformation("Applying update to tenant {TenantId} to version {TargetVersion} with mode {UpdateMode}",
            tenantId, targetVersion, updateMode);

        var result = new BlueprintUpdateResult();
        var correlationId = Guid.NewGuid();
        var plan = new UpdatePlan();

        try
        {
            // 0. AB#11302: one update of a blueprint at a time, so two never mix their backups.
            if (!options.DryRun)
            {
                plan.Lock = await LockSnapshotsAsync(tenantId, targetVersion.Name, options.Snapshot, cancellationToken)
                    .ConfigureAwait(false);
            }

            // 1. Get the version of *this* blueprint currently in effect on the tenant. Looked
            //    up by name: the tenant may carry other blueprints that were applied more
            //    recently, and the name-less lookup used to hand a foreign blueprint to the
            //    migration lookup below and to PreviousVersion (AB#4832).
            var currentInfo = await _blueprintHistory
                .GetCurrentByBlueprintNameAsync(tenantId, targetVersion.Name, cancellationToken)
                .ConfigureAwait(false);

            // 2. Preview the update first
            var preview = await PreviewUpdateCoreAsync(tenantId, targetVersion, updateMode, plan, cancellationToken)
                .ConfigureAwait(false);
            await PlanUpdateSnapshotAsync(tenantId, targetVersion, updateMode, options, plan, preview, cancellationToken)
                .ConfigureAwait(false);
            result.Reversibility = preview.Reversibility;
            result.NotRestorable.AddRange(preview.NotRestorable);

            // 3. Check for blocking conflicts. A conflict that the caller has
            // pre-resolved (anything other than Skip in ConflictResolutions) is
            // no longer blocking — Phase 2d wires those overrides through the
            // apply path. Skip resolutions and unresolved conflicts still block
            // unless ContinueOnError is set.
            var resolutionMap = options.ConflictResolutions ?? new Dictionary<string, ConflictResolution>();
            var unresolvedConflicts = preview.Conflicts
                .Where(c => !resolutionMap.TryGetValue(c.EntityId, out var r) || r == ConflictResolution.Skip)
                .ToList();

            if (unresolvedConflicts.Count > 0 && !options.ContinueOnError)
            {
                result.Success = false;
                result.Errors.Add("Update blocked by conflicts. Use ContinueOnError to proceed anyway.");
                foreach (var conflict in unresolvedConflicts)
                {
                    result.Errors.Add($"Conflict: {conflict.Description}");
                }
                await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                return result;
            }

            // 3a. AB#6550: the host's seed guards judge the target seed before the first change (also on a dry run,
            //     which then reports the refusal).
            if (_seedGuards.Count > 0)
            {
                var guardResult = new OperationResult();
                var target = await _blueprintCatalogManager.GetAsync(targetVersion, guardResult).ConfigureAwait(false);
                if (target == null || guardResult.HasErrors)
                {
                    guardResult.AddMessage(new OperationMessage(MessageLevel.Error, null, 56,
                        $"The seed guard could not read blueprint '{targetVersion.FullName}' from the catalog. Nothing was changed."));
                }
                else
                {
                    var updateVariables = await _variableProvider.GetVariablesAsync(tenantId, cancellationToken)
                        .ConfigureAwait(false);
                    await EvaluateSeedGuardsAsync(tenantId, targetVersion, target, BlueprintSeedGuardOperation.Update,
                            updateVariables, guardResult, cancellationToken)
                        .ConfigureAwait(false);
                }

                if (guardResult.HasErrors)
                {
                    result.Success = false;
                    result.Errors.AddRange(guardResult.Messages
                        .Where(m => m.MessageLevel is MessageLevel.Error or MessageLevel.FatalError)
                        .Select(m => m.MessageText));
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                    return result;
                }

                result.Warnings.AddRange(guardResult.Messages
                    .Where(m => m.MessageLevel == MessageLevel.Warning)
                    .Select(m => m.MessageText));
            }

            // 3b. AB#6871: tenant upgrade guard. The preview judged the CK models of the target as ONE set. A blocked
            //     set is refused before the first change (installation record, CK models and runtime data stay as
            //     they were) unless the caller forces it; a dry run only reports the blockers.
            result.CkUpdateSet.AddRange(preview.CkUpdateSet);
            var guardEnforced = options.CkUpgradeGuard != BlueprintCkUpgradeGuardMode.Off && _ckUpgradeGuard != null;
            if (preview.CkUpgradeBlockers.Count > 0)
            {
                result.CkUpgradeBlockers.AddRange(preview.CkUpgradeBlockers);
                if (options.DryRun)
                {
                    result.IsCkUpgradeBlocked = true;
                }
                else if (guardEnforced && options.CkUpgradeGuard == BlueprintCkUpgradeGuardMode.Enforce)
                {
                    result.Success = false;
                    result.IsCkUpgradeBlocked = true;
                    result.Errors.Add(
                        $"The CK models of '{targetVersion.FullName}' ({string.Join(", ", preview.CkUpdateSet)}) would " +
                        $"break {preview.CkUpgradeBlockers.Select(b => b.Dependent).Distinct(StringComparer.Ordinal).Count()} " +
                        $"installed model(s): {string.Join("; ", preview.CkUpgradeBlockers.Select(b => b.Message))}. " +
                        "Nothing was changed. Update the dependent models first, or repeat the request with " +
                        "ForceBreakingUpdate to proceed anyway.");
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                    return result;
                }
                else if (!guardEnforced)
                {
                    // Guard off (platform-internal callers): the blockers are information only.
                    result.CkUpgradeBlockers.Clear();
                }
                else
                {
                    _logger.LogInformation(
                        "Blueprint update of tenant {TenantId} to {TargetVersion} proceeds although its CK models break {Count} installed model(s) (forced)",
                        tenantId, targetVersion, preview.CkUpgradeBlockers.Count);
                }
            }
            else if (preview.CkUpgradeGuardError != null && guardEnforced && !options.DryRun)
            {
                result.Success = false;
                result.CkUpgradeGuardFailed = true;
                result.Errors.Add(
                    $"The CK upgrade guard could not judge the CK models of '{targetVersion.FullName}': " +
                    $"{preview.CkUpgradeGuardError}. Nothing was changed.");
                await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                return result;
            }

            // Handle dry run
            if (options.DryRun)
            {
                _logger.LogInformation("DryRun: Would apply update from {CurrentVersion} to {TargetVersion}",
                    currentInfo?.BlueprintId, targetVersion);

                result.Success = true;
                result.EntitiesAdded = preview.EntitiesToAdd;
                result.EntitiesUpdated = preview.EntitiesToUpdate;
                result.EntitiesUnchanged = preview.EntitiesUnchanged;
                result.EntitiesDeleted = preview.EntitiesToDelete;
                result.BlankedAttributes.AddRange(preview.BlankedAttributes);
                result.Warnings.AddRange(preview.Warnings);
                result.Warnings.Add("DryRun: No changes were made");
                return result;
            }

            // 4. Fetch target blueprint
            var operationResult = new OperationResult();
            var targetBlueprint = await _blueprintCatalogManager
                .GetAsync(targetVersion, operationResult)
                .ConfigureAwait(false);

            if (operationResult.HasErrors)
            {
                result.Success = false;
                foreach (var error in operationResult.Messages.Where(m => m.MessageLevel == MessageLevel.Error))
                {
                    result.Errors.Add(error.MessageText);
                }
                await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                return result;
            }

            var ckDependencies = targetBlueprint.CkModelDependencies ?? [];

            // AB#7991: with stream data off the service-managed System.StreamData model is not part of the update (its
            // archives are left out of the import, see ApplyDiffAsync), instead of failing on its unavailable floor.
            if (ckDependencies.Any(d => BlueprintStreamDataGate.IsStreamDataModel(d.Name))
                && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                ckDependencies = BlueprintStreamDataGate.WithoutStreamDataModel(ckDependencies);
                result.Warnings.Add(BlueprintStreamDataGate.ModelSkippedWarning(tenantId));
            }

            // 4a. AB#6672: same pre-flight as the first install, before any CK model is installed.
            if (ckDependencies.Count > 0 && !options.DryRun)
            {
                var rangeCheck = new OperationResult();
                await AddOutOfRangeInstalledCkModelErrorsAsync(tenantId, targetVersion, ckDependencies, rangeCheck,
                    cancellationToken).ConfigureAwait(false);
                if (rangeCheck.HasErrors)
                {
                    result.Success = false;
                    result.Errors.AddRange(rangeCheck.Messages
                        .Where(m => m.MessageLevel == MessageLevel.Error).Select(m => m.MessageText));
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                    return result;
                }
            }

            // 4a'. AB#11302: save what the update overwrites before its first change. No backup, no update - unless the
            //      caller accepts that explicitly.
            if (plan.Snapshot != null)
            {
                if (await SaveSnapshotAsync(tenantId, plan.Snapshot, options.Snapshot, cancellationToken)
                        .ConfigureAwait(false) is { } snapshotError)
                {
                    result.Success = false;
                    result.SnapshotErrorCode = snapshotError.Code;
                    result.Errors.Add(snapshotError.Message);
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                    return result;
                }

                result.SnapshotId = plan.Snapshot.Snapshot.Id.Length == 0 ? null : plan.Snapshot.Snapshot.Id;
            }

            // 4b. Install missing CK model schemas. A blueprint update may introduce
            //     new ckModelDependencies that the tenant has never seen — auto-import
            //     those before the upgrade step, mirroring ApplyBlueprintAsync. Skipped
            //     in DryRun mode (ImportCkModelAsync has no preview path; the update
            //     preview already warns that real apply will install).
            if (ckDependencies.Count > 0 && !options.DryRun)
            {
                foreach (var dep in ckDependencies)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var targetVersionRange = dep.ModelVersionRange.MinVersion;
                    if (targetVersionRange == null)
                    {
                        result.Success = false;
                        result.Errors.Add(
                            $"CK model dependency '{dep.Name}' has no minimum version in range '{dep.ModelVersionRange}'");
                        await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                        return result;
                    }

                    var concreteModelId = new CkModelId(dep.Name, targetVersionRange.ToString()!);
                    var installOpResult = new OperationResult();

                    try
                    {
                        await _runtimeRepositoryProvider.EnsureCkModelInstalledAsync(
                                tenantId, concreteModelId, installOpResult, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex,
                            "Failed to install CK model {ModelId} into tenant {TenantId}",
                            concreteModelId, tenantId);
                        result.Errors.Add($"Failed to install CK model '{concreteModelId}': {ex.Message}");
                    }

                    if (installOpResult.HasErrors || installOpResult.HasFatalErrors)
                    {
                        result.Errors.AddRange(installOpResult.Messages
                            .Where(m => m.MessageLevel is MessageLevel.Error or MessageLevel.FatalError)
                            .Select(m => m.MessageText));
                    }

                    if (result.Errors.Count > 0)
                    {
                        result.Success = false;
                        await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                        return result;
                    }
                }
            }

            // 4c. Execute CK model migrations if upgrading from a previous version
            if (ckDependencies.Count > 0)
            {
                var ckMigrationOptions = new CkMigrationOptions
                {
                    DryRun = options.DryRun,
                    ContinueOnError = options.ContinueOnError
                };

                var upgradeResult = await _ckModelUpgradeService.UpgradeModelsAsync(
                    tenantId, ckDependencies, ckMigrationOptions, null, cancellationToken)
                    .ConfigureAwait(false);

                if (!upgradeResult.Success)
                {
                    result.Success = false;
                    result.Errors.AddRange(upgradeResult.Errors.Select(e => $"CK model migration: {e}"));
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
                    return result;
                }

                result.Warnings.AddRange(upgradeResult.Warnings.Select(w => $"CK model migration: {w}"));

                _logger.LogInformation(
                    "CK model upgrades completed during update: {Upgraded} upgraded, {TotalAffected} entities affected",
                    upgradeResult.UpgradedModels.Count,
                    upgradeResult.TotalEntitiesAffected);
            }

            // 4d. Load the in-memory CK cache for the tenant. If we installed a new
            //     schema above, EnsureCkModelInstalledAsync unloaded the cache; the
            //     subsequent ApplyDiffAsync seed import needs the model graph populated.
            //     Skipped in DryRun mode since the diff path also no-ops there.
            if (!options.DryRun)
            {
                var tenantRepository = await _runtimeRepositoryProvider
                    .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
                if (tenantRepository != null)
                {
                    await tenantRepository.LoadCacheForTenantAsync(_ckCacheService).ConfigureAwait(false);
                }
            }

            // 5. Apply update based on mode
            await RenewSnapshotLockAsync(tenantId, plan.Lock, cancellationToken).ConfigureAwait(false);
            await CorrectSnapshotVerdictAsync(tenantId, plan.Snapshot, cancellationToken).ConfigureAwait(false);
            if (updateMode == BlueprintUpdateMode.Migration)
            {
                // Execute migration script
                var migrationRef = (targetBlueprint.Migrations ?? [])
                    .FirstOrDefault(m => m.FromVersion == currentInfo?.BlueprintId.Version.ToString());

                if (migrationRef != null)
                {
                    using var migrationStream = await _blueprintCatalogManager
                        .OpenBlueprintFileAsync(targetVersion, migrationRef.ScriptPath,
                            cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    var migration = await _migrationParser.ParseAsync(
                            migrationStream,
                            BlueprintFileDescription(targetVersion, migrationRef.ScriptPath),
                            cancellationToken)
                        .ConfigureAwait(false);

                    var migrationOptions = new BlueprintMigrationExecutionOptions
                    {
                        DryRun = options.DryRun,
                        ContinueOnError = options.ContinueOnError,
                        BlueprintSource = targetVersion.FullName
                    };

                    var migrationResult = await _migrationExecutor.ExecuteAsync(
                        tenantId, migration, migrationOptions, cancellationToken)
                        .ConfigureAwait(false);

                    result.Success = migrationResult.Success;
                    result.EntitiesAdded = migrationResult.EntitiesAdded;
                    result.EntitiesUpdated = migrationResult.EntitiesUpdated;
                    result.EntitiesDeleted = migrationResult.EntitiesDeleted;
                    result.EntitiesSkipped = migrationResult.SkippedSteps;
                    result.Errors.AddRange(migrationResult.Errors);
                    result.Warnings.AddRange(migrationResult.Warnings);
                }
                else if (!options.ContinueOnError)
                {
                    // Fail loudly. Falling back to Merge silently performed a different update
                    // than the operator asked for - the deletes and renames the script was meant
                    // to do simply did not happen, and the command still reported success
                    // (AB#4832). The preview above already raises a blocking conflict for this;
                    // this guard covers callers that pre-resolve conflicts or skip the preview.
                    result.Success = false;
                    result.Errors.Add(MissingMigrationScriptMessage(
                        targetVersion, currentInfo?.BlueprintId, targetBlueprint.Migrations));
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId)
                        .ConfigureAwait(false);
                    return result;
                }
                else
                {
                    result.Warnings.Add(
                        "No migration script found - applying seed data with Merge mode (ContinueOnError)");
                    await ApplyDiffAsync(tenantId, targetVersion, targetBlueprint,
                        BlueprintUpdateMode.Merge, options, result, currentInfo?.BlueprintId, plan.Snapshot, preview.Conflicts,
                        cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            else
            {
                // Mode-specific apply against the diff
                await ApplyDiffAsync(tenantId, targetVersion, targetBlueprint,
                    updateMode, options, result, currentInfo?.BlueprintId, plan.Snapshot, preview.Conflicts, cancellationToken)
                    .ConfigureAwait(false);
            }

            // 6. Advance the installation record, then record the update in history
            if (result.Success)
            {
                // One timestamp for both records so the installation row and the history
                // entry stay joinable.
                var appliedAt = DateTime.UtcNow;

                // The installation row is the live view of what is in effect on the tenant.
                // Without this upsert ListBlueprintInstallations keeps reporting the
                // pre-update version, UninstallAsync no longer matches the entities (they
                // are stamped with the target version, while the row still names the old
                // one) and the idempotency skip in ApplyBlueprintAsync misses — a stale row
                // lets an older version be installed over a newer one when the blueprint is
                // resolved as a transitive dependency.
                // Looked up by targetVersion.Name, the same key the history lookup above uses.
                var existingInstallation = await _installations
                    .GetByBlueprintNameAsync(tenantId, targetVersion.Name, cancellationToken)
                    .ConfigureAwait(false);

                try
                {
                    await UpsertInstallationAsync(
                            tenantId,
                            targetVersion,
                            existingInstallation,
                            // A blueprint that came in transitively stays a dependency
                            // across updates; no row at all means this was an explicitly
                            // requested root.
                            isDependency: existingInstallation?.IsDependency ?? false,
                            // The update path does not re-resolve blueprint dependencies —
                            // keep whatever the install path recorded.
                            resolvedDependencies: null,
                            appliedAt,
                            cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Fail loudly: the entities are already on the target version, so a
                    // silent divergence between record and reality is exactly the failure
                    // mode this write exists to prevent. No history entry is written, so a
                    // repeated update repairs both records idempotently.
                    _logger.LogError(ex,
                        "Entities of tenant {TenantId} were migrated to {TargetVersion} but the installation record could not be updated",
                        tenantId, targetVersion);

                    result.Success = false;
                    result.Errors.Add(
                        $"Blueprint entities were migrated to '{targetVersion.FullName}', but the installation record could not be updated: {ex.Message}. Re-run the update to repair the record.");
                    await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId)
                        .ConfigureAwait(false);
                    return result;
                }

                var blueprintInfo = new TenantBlueprintInfo
                {
                    BlueprintId = targetVersion,
                    AppliedAt = appliedAt,
                    ApplicationMode = updateMode == BlueprintUpdateMode.Migration
                        ? BlueprintApplicationMode.Migration
                        : BlueprintApplicationMode.Update,
                    PreviousVersion = currentInfo?.BlueprintId,
                    EntitiesCreated = result.EntitiesAdded,
                    EntitiesUpdated = result.EntitiesUpdated,
                    EntitiesDeleted = result.EntitiesDeleted
                };

                await _blueprintHistory.AddEntryAsync(tenantId, blueprintInfo, cancellationToken)
                    .ConfigureAwait(false);

                result.NewBlueprintInfo = blueprintInfo;
                if (plan.Snapshot != null)
                {
                    // Described at the end: the second capture may have added to it.
                    result.NotRestorable.Clear();
                    result.NotRestorable.AddRange(NotRestorable(plan.Snapshot.Snapshot));
                    result.Warnings.AddRange(DescribeReversibility(result.Reversibility, result.NotRestorable));
                }

                await FinishSnapshotAsync(tenantId, plan.Snapshot, result.Warnings.Add, cancellationToken)
                    .ConfigureAwait(false);

                _logger.LogInformation(
                    "Update applied successfully: {Added} added, {Updated} updated, {Deleted} deleted",
                    result.EntitiesAdded, result.EntitiesUpdated, result.EntitiesDeleted);

                await _notifications.NotifyUpdatedAsync(
                    new BlueprintUpdatedNotification(
                        tenantId,
                        targetVersion,
                        currentInfo?.BlueprintId,
                        updateMode,
                        result.EntitiesAdded,
                        result.EntitiesUpdated,
                        result.EntitiesDeleted,
                        correlationId,
                        appliedAt)
                    {
                        // AB#9578: the CK models the target version declares (before the stream-data gate).
                        CkModelDependencies = CkModelDependencyNames(targetBlueprint.CkModelDependencies ?? [])
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
            }
        }
        catch (SnapshotException ex)
        {
            _logger.LogWarning("Update of tenant {TenantId} to {TargetVersion} stopped: {ErrorCode}", tenantId, targetVersion,
                ex.Code);
            result.Success = false;
            result.SnapshotErrorCode = ex.Code;
            result.Errors.Add(ex.Message);
            await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying update to tenant {TenantId}", tenantId);
            result.Success = false;
            result.Errors.Add($"Failed to apply update: {ex.Message}");
            await NotifyUpdateFailedAsync(tenantId, targetVersion, result.Errors, correlationId).ConfigureAwait(false);
        }
        finally
        {
            await ReplaceIncompleteSnapshotAsync(tenantId, plan.Snapshot).ConfigureAwait(false);
            await ReleaseSnapshotLockAsync(tenantId, plan.Lock).ConfigureAwait(false);
        }

        return result;
    }

    private async Task NotifyUpdateFailedAsync(
        string tenantId,
        BlueprintId targetVersion,
        IReadOnlyList<string> errors,
        Guid correlationId)
    {
        try
        {
            await _notifications.NotifyOperationFailedAsync(
                new BlueprintOperationFailedNotification(
                    tenantId,
                    targetVersion,
                    Operation: "Update",
                    ErrorMessage: string.Join("; ", errors),
                    correlationId,
                    DateTime.UtcNow),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception notifyEx)
        {
            _logger.LogWarning(notifyEx, "Failed to publish BlueprintOperationFailed notification (Update)");
        }
    }

    /// <summary>
    /// Mode-specific write path used by <see cref="ApplyUpdateAsync"/>. Computes
    /// a diff (same logic as the preview) and applies the resulting buckets:
    /// <list type="bullet">
    /// <item><description>Safe — adds only entities not yet in the tenant.</description></item>
    /// <item><description>Merge — adds new entities and upserts locked entities.</description></item>
    /// <item><description>Full — adds, updates, and deletes orphan locked entities.</description></item>
    /// </list>
    /// Per-entity conflict resolutions from <paramref name="options"/> can promote
    /// otherwise-skipped unlocked conflicts back into the apply set (KeepBlueprint).
    /// </summary>
    private async Task ApplyDiffAsync(
        string tenantId,
        BlueprintId targetVersion,
        BlueprintMetaRootDto targetBlueprint,
        BlueprintUpdateMode mode,
        BlueprintUpdateOptions options,
        BlueprintUpdateResult result,
        BlueprintId? previousVersion,
        SnapshotPlan? snapshot,
        IReadOnlyCollection<BlueprintUpdateConflict> previewConflicts,
        CancellationToken cancellationToken)
    {
        var repository = await _runtimeRepositoryProvider
            .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            result.Errors.Add($"No runtime repository available for tenant {tenantId}");
            result.Success = false;
            return;
        }

        // Every log line of this apply (also the import command's) carries the tenant and the blueprint.
        using var logScope = BeginApplyLogScope(tenantId, targetVersion);
        var importCommand = _importRtModelCommandFactory();

        var diff = await ComputeUpdateDiffAsync(
            tenantId, targetVersion, targetBlueprint, mode, previousVersion, cancellationToken)
            .ConfigureAwait(false);

        result.Warnings.AddRange(diff.Warnings);
        result.TenantOwnedSkipped.AddRange(diff.TenantOwnedSkipped);
        result.TenantOwnedStaysDeleted.AddRange(diff.TenantOwnedStaysDeleted);
        result.TenantOwnedRefreshed.AddRange(diff.TenantOwnedRefreshed);
        result.TenantOwnedUpdateAvailable.AddRange(diff.TenantOwnedUpdateAvailable);

        // Apply user-supplied conflict resolutions to override the default Skip.
        var conflictOverrides = options.ConflictResolutions ?? new Dictionary<string, ConflictResolution>();
        ApplyConflictOverrides(diff, conflictOverrides, mode, result);

        // The preview could not see these (their type was not installed yet, or changed since), so nobody decided on them.
        var previewed = previewConflicts.Select(c => (c.EntityCkTypeId, c.EntityId, c.ConflictType)).ToHashSet();
        result.Warnings.AddRange(diff.Conflicts
            .Where(c => c.SuggestedResolution == ConflictResolution.Skip
                        && !previewed.Contains((c.EntityCkTypeId, c.EntityId, c.ConflictType)))
            .Select(c => $"Conflict found only after the CK models were updated, the entity is kept: {c.Description}"));

        // Bucket counts after overrides — mode-driven counts plus promoted
        // conflicts, which always apply regardless of mode (an explicit per-
        // entity override beats the mode default).
        // Updated = entities whose attributes actually move (AB#5297); the locked entities that
        // are re-applied verbatim are counted apart, so the result reads like the preview.
        var modeUpserts = mode == BlueprintUpdateMode.Safe ? 0 : diff.ToUpdate;
        var modeUnchanged = mode == BlueprintUpdateMode.Safe ? 0 : diff.Unchanged;
        var modeDeletes = mode == BlueprintUpdateMode.Full ? diff.EntitiesToDelete.Count : 0;
        result.EntitiesAdded += diff.EntitiesToAdd.Count;
        result.EntitiesUpdated += modeUpserts + diff.PromotedConflictUpserts.Count;
        result.EntitiesUnchanged += modeUnchanged;
        result.EntitiesDeleted += modeDeletes + diff.PromotedConflictDeletions.Count;
        result.EntitiesSkipped += diff.Conflicts.Count(c => c.SuggestedResolution == ConflictResolution.Skip)
                                  + diff.TenantOwnedSkipped.Count + diff.TenantOwnedStaysDeleted.Count;

        // Build the import set: Safe = Add only; Merge/Full = Add + Update.
        // Promoted KeepBlueprint upserts apply on top regardless of mode.
        var entitiesToImport = SelectImports(diff, mode);

        // AB#11302: the CK models are installed now; complete the backup before the first entity is written.
        await CompleteSnapshotAsync(repository, snapshot,
            ToSnapshotInput(diff, entitiesToImport, mode, options, targetVersion), cancellationToken).ConfigureAwait(false);

        if (entitiesToImport.Count > 0)
        {
            // AB#7121: refuse a new entity of a type whose method replaces the generic create, before any write
            // (an entity whose rtId exists in the tenant is upserted as before). Not softened by ContinueOnError.
            try
            {
                var createRefusals = await BlueprintGenericCreateGuard
                    .FindRefusalsAsync(_ckCacheService, repository, entitiesToImport).ConfigureAwait(false);
                if (createRefusals.Count > 0)
                {
                    result.Errors.AddRange(createRefusals.Select(BlueprintGenericCreateGuard.ToErrorString));
                    result.Success = false;
                    return;
                }

                // no identity edge of the update is dropped for a missing target.
                var identityEdgeRefusals = await BlueprintIdentityEdgeGuard
                    .FindMissingTargetsAsync(repository, entitiesToImport).ConfigureAwait(false);
                if (identityEdgeRefusals.Count > 0)
                {
                    result.Errors.AddRange(identityEdgeRefusals.Select(BlueprintIdentityEdgeGuard.ToErrorString));
                    result.Success = false;
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error checking blueprint entities for {BlueprintId}", targetVersion);
                result.Errors.Add($"Failed to check blueprint entities: {ex.Message}");
                result.Success = false;
                return;
            }

            try
            {
                var importRoot = new RtModelRootTcDto
                {
                    Dependencies = diff.IsStreamDataOff
                        ? BlueprintStreamDataGate.WithoutStreamDataModel(targetBlueprint.CkModelDependencies ?? [])
                        : targetBlueprint.CkModelDependencies?.ToList() ?? [],
                    Entities = entitiesToImport
                };

                // AB#7991: record which archives of the import the tenant does not hold yet; only those are activated.
                var archiveWarnings = new List<string>();
                var importedArchives = await BlueprintArchiveActivator.CollectAsync(repository, entitiesToImport,
                        ckTypeId => ArchiveDefinitionGuard.IsArchive(_ckCacheService, tenantId, ckTypeId, out _),
                        targetBlueprint, archiveWarnings)
                    .ConfigureAwait(false);
                result.Warnings.AddRange(archiveWarnings);

                var confirmations = ToImportConfirmations(options, result);
                await ImportWithTypeChangesAsync(repository, tenantId,
                    diff.TypeChanges.Where(c => entitiesToImport.Contains(c.Seed)).ToList(),
                    () => importCommand.ImportModelAsync(
                        repository,
                        importRoot,
                        ImportStrategy.Upsert,
                        cancellationToken,
                        options.AllowBlanking ? RtImportBlankingPolicy.Allow : RtImportBlankingPolicy.Keep,
                        confirmations)).ConfigureAwait(false);

                ReportBlankedAttributes(importCommand, diff.Blanked, options, confirmations, result);
                result.ArchiveColumnsAdded.AddRange(importCommand.ArchiveColumnAdditions);

                // AB#9651: seed edges to entities the tenant does not hold yet are kept and written once both ends exist.
                // An update result has no info list: message 74 (edges written) reaches only the log here.
                await ProcessDeferredSeedAssociationsAsync(importCommand, tenantId, repository, targetVersion,
                        entitiesToImport.Select(e => e.RtId).ToList(),
                        (level, _, text) =>
                        {
                            if (level == MessageLevel.Warning)
                            {
                                result.Warnings.Add(text);
                            }
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                ReportFormulaChanges(importCommand.ArchiveFormulaChanges, result);

                // The import committed; activate the archives it created and queue the new rollups' backfill.
                importedArchives.AddRange(diff.SkippedStreamDataArchives);
                result.ArchiveActivations.AddRange(await ActivateNewArchivesAsync(tenantId, importedArchives,
                        result.Warnings.Add, cancellationToken)
                    .ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error importing blueprint entities for {BlueprintId}", targetVersion);
                // AB#7997: the entities were committed; the additions that worked are reported with the failed ones.
                if (ex is ArchiveColumnAdditionFailedException columnFailure)
                {
                    result.ArchiveColumnsAdded.AddRange(columnFailure.Additions);
                    ReportFormulaChanges(importCommand.ArchiveFormulaChanges, result);
                    result.Errors.AddRange(importCommand.ArchiveFormulaChanges.Where(c => !c.Succeeded)
                        .Select(c => $"Formula of computed column '{c.Column}' of archive {c.ArchiveRtId} could not be changed: {c.Error}"));
                }

                // AB#8255: thrown after every addition and every formula change was tried.
                if (ex is ArchiveFormulaChangeFailedException formulaFailure)
                {
                    result.ArchiveColumnsAdded.AddRange(importCommand.ArchiveColumnAdditions);
                    ReportFormulaChanges(formulaFailure.Changes, result);
                }

                result.Errors.Add($"Failed to import blueprint entities: {ex.Message}");
                // AB#7872: a refused change of an activated archive is no error to continue over; the update did not
                // happen, and the blueprint must not report it as applied.
                if (!options.ContinueOnError || ex is ArchiveSchemaImmutableException or RollupSchemaImmutableException)
                {
                    result.Success = false;
                    return;
                }
            }
        }
        else
        {
            // Nothing to import; the archives left out because stream data is off are reported all the same.
            result.ArchiveActivations.AddRange(await ActivateNewArchivesAsync(tenantId, diff.SkippedStreamDataArchives,
                    result.Warnings.Add, cancellationToken)
                .ConfigureAwait(false));
        }

        // AB#6383: tenant-owned entities the tenant holds keep every attribute; only their blueprint
        // stamp moves to this version (a partial update, never a replace from the seed).
        if (diff.TenantOwnedStamps.Count > 0)
        {
            result.Errors.AddRange(await StampTenantOwnedEntitiesAsync(
                    repository, targetVersion, diff.TenantOwnedStamps, options.ContinueOnError)
                .ConfigureAwait(false));
            if (result.Errors.Count > 0 && !options.ContinueOnError)
            {
                result.Success = false;
                return;
            }
        }

        // Deletions: Full-mode orphan deletes plus any DeleteModified
        // conflicts the caller explicitly promoted via KeepBlueprint.
        var deletions = SelectDeletions(diff, mode);

        if (deletions.Count > 0)
        {
            await DeleteOrphanEntitiesAsync(repository, deletions, options, result, cancellationToken)
                .ConfigureAwait(false);
        }

        result.Success = result.Errors.Count == 0;
    }

    /// <summary>
    /// AB#6315: translates the caller's per-attribute confirmations into the engine's. Entries with
    /// an unparsable entity id are reported as a warning and ignored (never widened).
    /// </summary>
    internal static List<RtImportBlankingConfirmation>? ToImportConfirmations(
        BlueprintUpdateOptions options, BlueprintUpdateResult result)
    {
        if (options.AllowBlanking || options.ConfirmedBlankings is not { Count: > 0 })
        {
            return null;
        }

        var confirmations = new List<RtImportBlankingConfirmation>();
        foreach (var confirmation in options.ConfirmedBlankings)
        {
            if (OctoObjectId.TryParse(confirmation.RtId, out var rtId) &&
                !string.IsNullOrWhiteSpace(confirmation.AttributeName))
            {
                confirmations.Add(new RtImportBlankingConfirmation(rtId, confirmation.AttributeName));
            }
            else
            {
                result.Warnings.Add(
                    $"Ignored blanking confirmation with invalid entity id or attribute ('{confirmation.RtId}')");
            }
        }

        return confirmations;
    }

    /// <summary>
    /// AB#8255: lists the formula changes an update queued - as warnings too, so every client shows them (a backfill
    /// runs). A failed change is in <see cref="BlueprintUpdateResult.Errors" /> through the exception message.
    /// </summary>
    private static void ReportFormulaChanges(IReadOnlyList<RtImportComputedFormulaChange> changes,
        BlueprintUpdateResult result)
    {
        result.ArchiveFormulaChanges = changes.ToList();
        foreach (var change in changes.Where(c => c.Succeeded))
        {
            result.Warnings.Add(DescribeFormulaChange(change));
        }
    }

    private static string DescribeFormulaChange(RtImportComputedFormulaChange change) =>
        $"Formula of computed column '{change.Column}' of activated archive {change.ArchiveRtId}" +
        $"{(string.IsNullOrEmpty(change.ArchiveWellKnownName) ? string.Empty : $" ('{change.ArchiveWellKnownName}')")} " +
        "differs from the seed: changed as a new column version with backfill" +
        $"{(change.BackfillJobRtId is { } job ? $" (job {job})" : string.Empty)}; reads keep the previous values until it is done";

    /// <summary>
    /// AB#6315: puts the attributes the seed would blank into the result - applied or kept, so a
    /// kept tenant value is never silent. Starts from the diff (with summaries) and adds what the
    /// import's own guard reported beyond it (e.g. an entity promoted by a conflict resolution).
    /// </summary>
    internal void ReportBlankedAttributes(
        IImportRtModelCommand importCommand,
        IReadOnlyList<BlueprintBlankedAttribute> detected,
        BlueprintUpdateOptions options,
        List<RtImportBlankingConfirmation>? confirmations,
        BlueprintUpdateResult result)
    {
        var guardEntries = importCommand.GuardEntries;
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var blanked in detected)
        {
            var applied = options.AllowBlanking ||
                          (confirmations?.Any(c => c.RtId.ToString() == blanked.RtId &&
                                                   string.Equals(c.AttributeName, blanked.AttributeName,
                                                       StringComparison.OrdinalIgnoreCase)) ?? false);
            result.BlankedAttributes.Add(new BlueprintBlankedAttribute
            {
                RtId = blanked.RtId,
                CkTypeId = blanked.CkTypeId,
                AttributeName = blanked.AttributeName,
                Reason = blanked.Reason,
                CurrentSummary = blanked.CurrentSummary,
                IncomingSummary = blanked.IncomingSummary,
                AppliedOnUpdate = applied
            });
            reported.Add($"{blanked.RtId}/{blanked.AttributeName}");
        }

        foreach (var entry in guardEntries)
        {
            if (reported.Add($"{entry.RtId}/{entry.AttributeName}"))
            {
                result.BlankedAttributes.Add(new BlueprintBlankedAttribute
                {
                    RtId = entry.RtId.ToString() ?? string.Empty,
                    CkTypeId = entry.CkTypeId.ToString(),
                    AttributeName = entry.AttributeName,
                    Reason = entry.Reason.ToString(),
                    AppliedOnUpdate = entry.Applied
                });
            }
        }

        var kept = result.BlankedAttributes.Count(b => !b.AppliedOnUpdate);
        if (kept > 0)
        {
            result.Warnings.Add(
                $"{kept} attribute(s) were kept because the seed would have blanked them; confirm explicitly (AllowBlanking / ConfirmedBlankings) to apply (see BlankedAttributes)");
        }
    }

    private static void ApplyConflictOverrides(
        BlueprintUpdateDiff diff,
        Dictionary<string, ConflictResolution> resolutions,
        BlueprintUpdateMode mode,
        BlueprintUpdateResult result)
    {
        if (resolutions.Count == 0)
        {
            return;
        }

        foreach (var conflict in diff.Conflicts.ToList())
        {
            if (!resolutions.TryGetValue(conflict.EntityId, out var resolution))
            {
                continue;
            }

            if (resolution != ConflictResolution.KeepBlueprint)
            {
                // KeepUser / Skip / Merge — leave the conflict in place, no action.
                conflict.SuggestedResolution = resolution;
                continue;
            }

            // Promote: an unlocked update/delete now goes through.
            conflict.SuggestedResolution = ConflictResolution.KeepBlueprint;

            var identity = SeedIdentity(conflict.EntityCkTypeId ?? string.Empty, conflict.EntityId);
            switch (conflict.ConflictType)
            {
                case ConflictType.UserModified:
                    if (diff.ConflictSeedEntities.TryGetValue(identity, out var seed))
                    {
                        // Re-lock so the next diff sees this as a normal locked update
                        // instead of conflicting again, then push into the apply set.
                        // The seed already carries the new blueprint source + applied-at
                        // stamps from LoadAndTagSeedAsync.
                        SetOrReplaceAttribute(seed, RtBlueprintLockedAttrId, true);
                        diff.PromotedConflictUpserts.Add(seed);
                    }
                    else
                    {
                        result.Warnings.Add(
                            $"KeepBlueprint override on UserModified conflict for '{conflict.EntityId}' " +
                            "could not be applied: seed entity was not captured during diff");
                    }
                    break;
                case ConflictType.DeleteModified when mode == BlueprintUpdateMode.Full:
                    if (diff.ConflictDeletionTargets.TryGetValue(identity, out var target))
                    {
                        diff.PromotedConflictDeletions.Add(target);
                    }
                    else
                    {
                        result.Warnings.Add(
                            $"KeepBlueprint override on DeleteModified conflict for '{conflict.EntityId}' " +
                            "could not be applied: deletion target was not captured during diff");
                    }
                    break;
                case ConflictType.DeleteModified:
                    result.Warnings.Add(
                        $"KeepBlueprint override on DeleteModified conflict for '{conflict.EntityId}' " +
                        $"requires Full mode; current mode is {mode}");
                    break;
            }
        }
    }

    /// <summary>
    /// AB#6383: moves the blueprint stamp of a tenant-owned entity the tenant holds to the target
    /// version - unlocked, new <c>rtBlueprintSource</c>, new <c>rtBlueprintAppliedAt</c> - and writes
    /// nothing else. The entity is the one read from the tenant, so every other attribute is passed
    /// through untouched.
    /// </summary>
    private async Task<List<string>> StampTenantOwnedEntitiesAsync(
        IRuntimeRepository repository,
        BlueprintId targetVersion,
        IReadOnlyList<(RtCkId<CkTypeId> CkTypeId, RtEntity Entity)> stamps,
        bool continueOnError)
    {
        var errors = new List<string>();
        var session = await repository.GetSessionAsync().ConfigureAwait(false);
        var appliedAt = DateTime.UtcNow;
        foreach (var (ckTypeId, entity) in stamps)
        {
            try
            {
                entity.SetAttributeValueNonNullable("RtBlueprintSource", AttributeValueTypesDto.String,
                    targetVersion.FullName);
                entity.SetAttributeValueNonNullable("RtBlueprintLocked", AttributeValueTypesDto.Boolean, false);
                entity.SetAttributeValueNonNullable("RtBlueprintAppliedAt", AttributeValueTypesDto.DateTime,
                    appliedAt);
                await repository.UpdateOneRtEntityByIdAsync(session, ckTypeId, entity.RtId, entity)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Failed to refresh the blueprint stamp of tenant-owned entity {RtId}",
                    entity.RtId);
                errors.Add(
                    $"Failed to refresh the blueprint stamp of tenant-owned entity '{entity.RtWellKnownName ?? entity.RtId.ToString()}': {ex.Message}");
                if (!continueOnError)
                {
                    break;
                }
            }
        }

        return errors;
    }

    /// <summary>The seed entities whose rtId is stored under another type of the collection, with that type.</summary>
    private async Task<List<(RtEntityTcDto Seed, RtCkId<CkTypeId> StoredType)>> FindTypeChangesAsync(
        IRuntimeRepository repository, string tenantId, IEnumerable<RtEntityTcDto> seeds)
    {
        var changes = new List<(RtEntityTcDto, RtCkId<CkTypeId>)>();
        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        foreach (var collection in seeds.Where(s => !s.RtId.Equals(OctoObjectId.Empty))
                     .GroupBy(s => CollectionOf(tenantId, s.CkTypeId)))
        {
            if (collection.Key == null)
            {
                continue;
            }

            var stored = (await repository.GetRtEntitiesByIdAsync(session, collection.Key,
                    collection.Select(s => s.RtId).Distinct().ToList(), RtEntityQueryOptions.Create()).ConfigureAwait(false))
                .Items.ToDictionary(e => e.RtId);
            foreach (var seed in collection)
            {
                if (stored.TryGetValue(seed.RtId, out var entity) && !IsStoredAs(entity, seed.CkTypeId))
                {
                    changes.Add((seed, entity.CkTypeId!));
                }
            }
        }

        return changes;
    }

    /// <summary>
    /// An association stores the type of both ends. Before the import gives entities another type, their associations (also
    /// those of other entities to them) get it: the import takes an association with the same ids and role for already there,
    /// and replaces a to-one association only when it finds it under the new type. An import can fail before or after its
    /// commit, so after a failure the associations of the entities that still have the old type get that type back.
    /// </summary>
    private async Task ImportWithTypeChangesAsync(IRuntimeRepository repository, string tenantId,
        IReadOnlyCollection<(RtEntityTcDto Seed, RtCkId<CkTypeId> StoredType)> typeChanges, Func<Task> import)
    {
        await MoveAssociationsAsync(repository,
            typeChanges.Select(c => (c.Seed.RtId, c.StoredType, c.Seed.CkTypeId)).ToList()).ConfigureAwait(false);
        try
        {
            await import().ConfigureAwait(false);
        }
        catch when (typeChanges.Count > 0)
        {
            try
            {
                var notImported = await FindTypeChangesAsync(repository, tenantId, typeChanges.Select(c => c.Seed))
                    .ConfigureAwait(false);
                await MoveAssociationsAsync(repository,
                    notImported.Select(c => (c.Seed.RtId, c.Seed.CkTypeId, c.StoredType)).ToList()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The failure of the import is the one to report.
                _logger.LogError(ex,
                    "The associations of {Count} entities of tenant {TenantId} could not be given their stored type back",
                    typeChanges.Count, tenantId);
            }

            throw;
        }
    }

    /// <summary>Replaces the type of the named entities in all their associations, in one transaction.</summary>
    private static async Task MoveAssociationsAsync(IRuntimeRepository repository,
        IReadOnlyCollection<(OctoObjectId RtId, RtCkId<CkTypeId> From, RtCkId<CkTypeId> To)> typeChanges)
    {
        if (typeChanges.Count == 0)
        {
            return;
        }

        var session = await repository.GetSessionAsync().ConfigureAwait(false);
        session.StartTransaction();
        try
        {
            var moved = new Dictionary<OctoObjectId, RtAssociation>();
            foreach (var (rtId, from, to) in typeChanges)
            {
                foreach (var direction in new[] { GraphDirections.Outbound, GraphDirections.Inbound })
                {
                    var found = await repository.GetRtAssociationsAsync(session, new RtEntityId(from, rtId),
                        RtAssociationExtendedQueryOptions.Create(direction)).ConfigureAwait(false);
                    foreach (var item in found.Items)
                    {
                        // An association between two of them is found twice: both ends change in one object.
                        if (!moved.TryGetValue(item.AssociationId, out var association))
                        {
                            moved[item.AssociationId] = association = item;
                        }

                        if (direction == GraphDirections.Outbound)
                        {
                            association.OriginCkTypeId = to;
                        }
                        else
                        {
                            association.TargetCkTypeId = to;
                        }
                    }
                }
            }

            if (moved.Count > 0)
            {
                await repository.DeleteRtAssociationsByIdAsync(session, moved.Keys).ConfigureAwait(false);
                await repository.BulkRtAssociationsAsync(session, moved.Values,
                    new BulkOperationOptions { InsertStrategy = BulkInsertStrategies.InsertOnly }).ConfigureAwait(false);
            }

            await session.CommitTransactionAsync().ConfigureAwait(false);
        }
        catch
        {
            await session.AbortTransactionAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task DeleteOrphanEntitiesAsync(
        IRuntimeRepository repository,
        List<DeletionTarget> targets,
        BlueprintUpdateOptions options,
        BlueprintUpdateResult result,
        CancellationToken cancellationToken)
    {
        var session = await repository.GetSessionAsync().ConfigureAwait(false);
        foreach (var target in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await repository.DeleteOneRtEntityByRtIdAsync(
                    session,
                    target.CkTypeId,
                    target.RtId,
                    DeleteOptions.Erase).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to delete orphan blueprint entity {RtId} ({Key})",
                    target.RtId, target.Key);
                result.Errors.Add(
                    $"Failed to delete orphan entity '{target.WellKnownName ?? target.Key}': {ex.Message}");

                if (!options.ContinueOnError)
                {
                    return;
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<TenantBlueprintInfo>> GetHistoryAsync(
        string tenantId,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug("Getting blueprint history for tenant {TenantId}", tenantId);

        return await _blueprintHistory.GetHistoryAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<BlueprintUninstallResult> UninstallAsync(
        string tenantId,
        string blueprintName,
        bool cascade = false,
        CancellationToken cancellationToken = default) =>
        UninstallCoreAsync(tenantId, blueprintName, cascade, new UninstallRun(dryRun: false), cancellationToken);

    /// <inheritdoc />
    public Task<BlueprintUninstallResult> PreviewUninstallAsync(
        string tenantId,
        string blueprintName,
        bool cascade = false,
        CancellationToken cancellationToken = default) =>
        UninstallCoreAsync(tenantId, blueprintName, cascade, new UninstallRun(dryRun: true), cancellationToken);

    /// <summary>
    /// AB#8966: the state one uninstall (or its dry run) shares across the cascaded blueprints. A dry run changes nothing,
    /// so it remembers here what the real run would already have removed when the next blueprint is handled.
    /// </summary>
    private sealed class UninstallRun(bool dryRun)
    {
        public bool DryRun { get; } = dryRun;

        /// <summary>Names of the blueprints removed (dry run: that would be removed) so far.</summary>
        public HashSet<string> RemovedBlueprints { get; } = new(StringComparer.Ordinal);

        /// <summary>The entities erased (dry run: that would be erased) so far, by CK type and rtId.</summary>
        public HashSet<UninstallEntityKey> DeletedEntities { get; } = [];

        /// <summary>
        /// Names of the blueprints whose uninstall has started and not finished: the orphan cleanup of a dependent never
        /// uninstalls one of them (it is being uninstalled further up the cascade).
        /// </summary>
        public HashSet<string> ActiveBlueprints { get; } = new(StringComparer.Ordinal);
    }

    private async Task<BlueprintUninstallResult> UninstallCoreAsync(
        string tenantId,
        string blueprintName,
        bool cascade,
        UninstallRun run,
        CancellationToken cancellationToken)
    {
        var result = new BlueprintUninstallResult { DryRun = run.DryRun };
        var correlationId = Guid.NewGuid();

        _logger.LogInformation(
            "Uninstalling blueprint '{BlueprintName}' from tenant {TenantId} (cascade={Cascade}, dryRun={DryRun})",
            blueprintName, tenantId, cascade, run.DryRun);

        var installation = run.RemovedBlueprints.Contains(blueprintName)
            ? null
            : await _installations
                .GetByBlueprintNameAsync(tenantId, blueprintName, cancellationToken)
                .ConfigureAwait(false);

        if (installation == null)
        {
            result.Success = false;
            result.Errors.Add($"Blueprint '{blueprintName}' is not installed on tenant '{tenantId}'.");
            await NotifyUninstallFailedAsync(run, tenantId, null, result.Errors, correlationId).ConfigureAwait(false);
            return result;
        }

        result.UninstalledBlueprintId = installation.BlueprintId;

        run.ActiveBlueprints.Add(blueprintName);
        try
        {
            return await UninstallInstalledAsync(tenantId, blueprintName, cascade, run, installation, result, correlationId,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            run.ActiveBlueprints.Remove(blueprintName);
        }
    }

    private async Task<BlueprintUninstallResult> UninstallInstalledAsync(
        string tenantId,
        string blueprintName,
        bool cascade,
        UninstallRun run,
        BlueprintInstallation installation,
        BlueprintUninstallResult result,
        Guid correlationId,
        CancellationToken cancellationToken)
    {
        // Refcount: any other installation that lists this blueprint as a dep blocks uninstall.
        var allInstalled = await _installations.GetInstalledAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        var dependents = allInstalled
            .Where(other => other.BlueprintId.Name != blueprintName
                && !run.RemovedBlueprints.Contains(other.BlueprintId.Name)
                && other.ResolvedDependencies.Any(d => d.Name == blueprintName))
            .Select(other => other.BlueprintId)
            .ToList();

        if (dependents.Count > 0 && !cascade)
        {
            result.Success = false;
            result.BlockingDependents = dependents;
            result.Errors.Add(
                $"Cannot uninstall '{blueprintName}': still required by " +
                string.Join(", ", dependents.Select(d => d.FullName)) +
                ". Re-run with cascade to remove dependents as well.");
            await NotifyUninstallFailedAsync(
                run, tenantId, installation.BlueprintId, result.Errors, correlationId)
                .ConfigureAwait(false);
            return result;
        }

        // Cascade: uninstall the dependents first (recursive).
        if (cascade)
        {
            foreach (var dependentId in dependents)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (run.RemovedBlueprints.Contains(dependentId.Name))
                {
                    continue; // removed by the cascade of an earlier dependent
                }

                var depResult = await UninstallCoreAsync(
                        tenantId, dependentId.Name, cascade: true, run, cancellationToken)
                    .ConfigureAwait(false);
                if (!depResult.Success)
                {
                    // What the dependent erased before it failed stays erased; report it.
                    AddCascadedOutcome(result, depResult);
                    result.Success = false;
                    result.Errors.AddRange(depResult.Errors);
                    await NotifyUninstallFailedAsync(
                        run, tenantId, installation.BlueprintId, result.Errors, correlationId)
                        .ConfigureAwait(false);
                    return result;
                }
                AddCascadedOutcome(result, depResult);
                result.CascadedDependencies.Add(dependentId);
                result.CascadedDependencies.AddRange(depResult.CascadedDependencies);
            }
        }

        // Remove the entities owned by this blueprint.
        try
        {
            await DeleteBlueprintOwnedEntitiesAsync(
                    tenantId, installation.BlueprintId, result, run, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting entities for blueprint {BlueprintId} on tenant {TenantId}",
                installation.BlueprintId, tenantId);
            result.Success = false;
            result.Errors.Add($"Failed to delete blueprint entities: {ex.Message}");
            await NotifyUninstallFailedAsync(
                run, tenantId, installation.BlueprintId, result.Errors, correlationId)
                .ConfigureAwait(false);
            return result;
        }

        if (!run.DryRun)
        {
            await _installations.RemoveAsync(tenantId, blueprintName, cancellationToken).ConfigureAwait(false);
            await RemoveDeferredSeedAssociationsAsync(tenantId, blueprintName, cancellationToken).ConfigureAwait(false);
            await RemoveSnapshotsAsync(tenantId, blueprintName, result.Warnings, cancellationToken).ConfigureAwait(false);
        }
        run.RemovedBlueprints.Add(blueprintName);

        // Cascade transitive deps that are now orphaned and originally came in as dependencies.
        if (cascade)
        {
            foreach (var depBpId in installation.ResolvedDependencies)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Removed already, or being uninstalled further up the cascade (an ancestor of this call).
                var depRow = run.RemovedBlueprints.Contains(depBpId.Name) || run.ActiveBlueprints.Contains(depBpId.Name)
                    ? null
                    : await _installations
                        .GetByBlueprintNameAsync(tenantId, depBpId.Name, cancellationToken)
                        .ConfigureAwait(false);
                if (depRow == null || !depRow.IsDependency)
                {
                    // Either already removed or originally an explicit install — leave it alone.
                    continue;
                }

                // Is anyone else still referencing this dep?
                var remaining = await _installations
                    .GetInstalledAsync(tenantId, cancellationToken).ConfigureAwait(false);
                var stillReferenced = remaining.Any(other =>
                    other.BlueprintId.Name != depBpId.Name
                    && !run.RemovedBlueprints.Contains(other.BlueprintId.Name)
                    && other.ResolvedDependencies.Any(d => d.Name == depBpId.Name));

                if (stillReferenced)
                {
                    continue;
                }

                var cascadeResult = await UninstallCoreAsync(
                        tenantId, depBpId.Name, cascade: true, run, cancellationToken)
                    .ConfigureAwait(false);
                if (cascadeResult.Success)
                {
                    result.CascadedDependencies.Add(depBpId);
                    result.CascadedDependencies.AddRange(cascadeResult.CascadedDependencies);
                    AddCascadedOutcome(result, cascadeResult);
                }
                else
                {
                    AddCascadedOutcome(result, cascadeResult);
                    result.Warnings.AddRange(cascadeResult.Errors
                        .Select(e => $"Cascade of '{depBpId.FullName}' failed: {e}"));
                }
            }
        }

        result.Success = result.Errors.Count == 0;

        if (result.Success && !run.DryRun)
        {
            try
            {
                await _notifications.NotifyUninstalledAsync(
                    new BlueprintUninstalledNotification(
                        tenantId,
                        installation.BlueprintId,
                        result.CascadedDependencies,
                        correlationId,
                        DateTime.UtcNow),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception notifyEx)
            {
                _logger.LogWarning(notifyEx,
                    "Failed to publish BlueprintUninstalled notification for {BlueprintId}",
                    installation.BlueprintId);
            }
        }

        return result;
    }

    private static void AddCascadedOutcome(BlueprintUninstallResult result, BlueprintUninstallResult cascaded)
    {
        result.EntitiesDeleted += cascaded.EntitiesDeleted;
        result.DeletedEntities.AddRange(cascaded.DeletedEntities);
        result.TenantOwnedKept.AddRange(cascaded.TenantOwnedKept);
        result.Warnings.AddRange(cascaded.Warnings);
    }

    private async Task NotifyUninstallFailedAsync(
        UninstallRun run,
        string tenantId,
        BlueprintId? blueprintId,
        IReadOnlyList<string> errors,
        Guid correlationId)
    {
        if (run.DryRun)
        {
            return; // a dry run changes nothing and announces nothing
        }

        try
        {
            await _notifications.NotifyOperationFailedAsync(
                new BlueprintOperationFailedNotification(
                    tenantId,
                    blueprintId,
                    Operation: "Uninstall",
                    ErrorMessage: string.Join("; ", errors),
                    correlationId,
                    DateTime.UtcNow),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception notifyEx)
        {
            _logger.LogWarning(notifyEx, "Failed to publish BlueprintOperationFailed notification (Uninstall)");
        }
    }

    /// <summary>
    /// AB#8966: the identity of an entity in an uninstall - its CK type plus its rtId. Seeds reuse an rtId across CK types
    /// (the seed loader checks duplicates by the same pair).
    /// </summary>
    private readonly record struct UninstallEntityKey(string CkTypeId, OctoObjectId RtId)
    {
        public static UninstallEntityKey Of(RtCkId<CkTypeId>? ckTypeId, OctoObjectId rtId) =>
            new(ckTypeId?.ToString() ?? string.Empty, rtId);
    }

    /// <summary>An entity an uninstall erases: a locked one, or a tenant-owned seed entity that is unedited (AB#8966).</summary>
    private sealed record UninstallCandidate(RtCkId<CkTypeId> CkTypeId, RtEntity Entity, string Key)
    {
        public UninstallEntityKey Identity => UninstallEntityKey.Of(CkTypeId, Entity.RtId);
    }

    /// <summary>
    /// Erases the entities owned by the blueprint (in a dry run: only reports them) and fills
    /// <see cref="BlueprintUninstallResult.EntitiesDeleted" />, <see cref="BlueprintUninstallResult.DeletedEntities" />
    /// and <see cref="BlueprintUninstallResult.TenantOwnedKept" />.
    /// <list type="bullet">
    /// <item>Locked entities are erased.</item>
    /// <item>
    /// AB#8966: tenant-owned seed entities (the seed sets <c>rtBlueprintLocked: false</c>) are erased when they are
    /// unedited - their content equals the seed of the installed version, the comparison of the AB#8778 update rule
    /// (<see cref="BlueprintEntityComparer" />, no stored hash) - and they share no association with an entity that stays
    /// in the tenant (see <see cref="UninstallReferences" />). Edited, referenced and not comparable ones are kept and
    /// listed. "Referenced" is decided to a fixpoint: keeping an entity can make another candidate referenced (an edited
    /// page keeps its unedited versions), and it is decided again when an erase fails.
    /// </item>
    /// <item>Other unlocked entities (a product-owned seed entity the tenant unlocked) are kept as user data, with a warning.</item>
    /// </list>
    /// </summary>
    /// <remarks>
    /// We do not have a global "scan every collection" primitive, so we
    /// re-read the blueprint's seed data and use that as the index of which
    /// CK types this blueprint owns. The matching tenant rows are then
    /// filtered to <c>rtBlueprintSource = blueprint.FullName</c> before
    /// deletion to avoid clobbering rows that other blueprints adopted.
    /// Erasing an entity removes its associations (graph rule engine), so no association is left pointing to it.
    /// </remarks>
    private async Task DeleteBlueprintOwnedEntitiesAsync(
        string tenantId,
        BlueprintId blueprintId,
        BlueprintUninstallResult result,
        UninstallRun run,
        CancellationToken cancellationToken)
    {
        var opResult = new OperationResult();
        var catalogBlueprint = await _blueprintCatalogManager
            .GetAsync(blueprintId, opResult).ConfigureAwait(false);
        var seedDataPaths = BlueprintSeedData.ResolvePaths(catalogBlueprint);
        if (opResult.HasErrors || seedDataPaths.Count == 0)
        {
            // No seed data → nothing to erase.
            return;
        }

        var variables = await _variableProvider.GetVariablesAsync(tenantId, cancellationToken)
            .ConfigureAwait(false);
        var seedRoot = await LoadAndTagSeedAsync(blueprintId, seedDataPaths, variables, opResult,
                loadedFiles: null, cancellationToken)
            .ConfigureAwait(false);
        if (seedRoot == null)
        {
            result.Warnings.AddRange(opResult.Messages
                .Where(m => m.MessageLevel == MessageLevel.Error)
                .Select(m => m.MessageText));
            return;
        }

        var repository = await _runtimeRepositoryProvider
            .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            throw new InvalidOperationException(
                $"No runtime repository available for tenant '{tenantId}'");
        }

        var session = await repository.GetSessionAsync().ConfigureAwait(false);

        var lockedTargets = new List<UninstallCandidate>();
        var candidates = new Dictionary<UninstallEntityKey, UninstallCandidate>();
        var kept = new List<BlueprintTenantOwnedKeptEntity>();
        var namedBySeed = new SeedIdentities(seedRoot.Entities, (a, b) => ShareACollection(tenantId, a, b));
        // Seed entities the tenant holds under another blueprint's source: they stay and belong to that blueprint.
        var adoptedIdentities = new HashSet<UninstallEntityKey>();
        // Every entity of this blueprint's seed: the seed identities and the tenant entities held for them. A seed-declared
        // link of a candidate is its own only when the other end lies outside this set.
        var seedIdentities = new HashSet<UninstallEntityKey>(seedRoot.Entities
            .Where(e => !e.RtId.Equals(OctoObjectId.Empty))
            .Select(e => UninstallEntityKey.Of(e.CkTypeId, e.RtId)));

        foreach (var typeGroup in seedRoot.Entities.GroupBy(e => e.CkTypeId))
        {
            var ckTypeId = typeGroup.Key;

            IResultSet<RtEntity> tenantEntities;
            try
            {
                tenantEntities = await repository.GetRtEntitiesByTypeAsync(
                    session, ckTypeId, RtEntityQueryOptions.Create()).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result.Warnings.Add(
                    $"Could not query tenant entities for type {ckTypeId}: {ex.Message}");
                continue;
            }

            var seedByKey = new Dictionary<string, RtEntityTcDto>(StringComparer.Ordinal);
            foreach (var seed in typeGroup)
            {
                var seedKey = seed.RtWellKnownName ?? seed.RtId.ToString();
                if (!string.IsNullOrEmpty(seedKey))
                {
                    seedByKey[seedKey] = seed;
                }
            }

            var tenantAnyByKey = IndexByKey(tenantEntities.Items, ckTypeId, namedBySeed);

            // Locked entities and unlocked copies of product-owned seed entities: as before AB#8966, matched by key.
            foreach (var entity in tenantEntities.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var key = entity.RtWellKnownName ?? entity.RtId.ToString();
                if (string.IsNullOrEmpty(key) || !seedByKey.TryGetValue(key!, out var seed)
                                              || (!IsStoredAs(entity, ckTypeId) && !entity.RtId.Equals(seed.RtId)))
                {
                    continue; // also an entity of a derived type that only shares the well-known name (AB#11340)
                }

                var source = entity.GetAttributeStringValueOrDefault("RtBlueprintSource");
                if (source != blueprintId.FullName)
                {
                    // Adopted by another blueprint — leave it alone; for the reference rules it is outside this blueprint.
                    adoptedIdentities.Add(UninstallEntityKey.Of(ckTypeId, entity.RtId));
                    continue;
                }

                seedIdentities.Add(UninstallEntityKey.Of(ckTypeId, entity.RtId));
                var locked = entity.GetAttributeValueOrDefault<bool>("RtBlueprintLocked") ?? true;
                if (locked)
                {
                    lockedTargets.Add(new UninstallCandidate(ckTypeId, entity, key!));
                    continue;
                }

                if (!IsTenantOwnedSeed(seed))
                {
                    result.Warnings.Add(
                        $"Entity '{key}' (type {ckTypeId}) is unlocked; keeping as user data.");
                }
                // Tenant-owned seed entities: classified below.
            }

            // AB#8966: the unlocked tenant-owned seed entities of this blueprint the tenant holds.
            _ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var ckTypeGraph);
            foreach (var seed in typeGroup.Where(IsTenantOwnedSeed))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var key = seed.RtWellKnownName
                    ?? (seed.RtId.Equals(OctoObjectId.Empty) ? null : seed.RtId.ToString());
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                var held = FindTenantEntity(tenantAnyByKey, key!, seed);
                if (held == null)
                {
                    continue; // deleted by the tenant
                }

                if (held.GetAttributeStringValueOrDefault("RtBlueprintSource") != blueprintId.FullName)
                {
                    adoptedIdentities.Add(UninstallEntityKey.Of(ckTypeId, held.RtId));
                    continue; // adopted by another blueprint: outside this blueprint for the reference rules
                }

                seedIdentities.Add(UninstallEntityKey.Of(ckTypeId, held.RtId));
                if (held.GetAttributeValueOrDefault<bool>("RtBlueprintLocked") ?? true)
                {
                    // Locked (erased above when matched).
                    continue;
                }

                var reason = ClassifyTenantOwnedForUninstall(tenantId, ckTypeGraph, ckTypeId, key!, seed, held);
                if (reason == null)
                {
                    var candidate = new UninstallCandidate(ckTypeId, held, key!);
                    candidates[candidate.Identity] = candidate;
                }
                else
                {
                    kept.Add(ToKeptEntity(key!, ckTypeId, held, reason.Value));
                }
            }
        }

        var references = candidates.Count > 0
            ? await UninstallReferences.LoadAsync(repository, session, seedRoot, seedIdentities, adoptedIdentities,
                    candidates.Values,
                    seedIdentities.Concat(lockedTargets.Select(t => t.Identity)).Concat(candidates.Keys)
                        .Concat(run.DeletedEntities),
                    (originType, roleId) => IsToOneOutbound(tenantId, originType, roleId))
                .ConfigureAwait(false)
            : null;

        // Erased or still to be erased in this run; an erase that fails takes its entity out again.
        var gone = new HashSet<UninstallEntityKey>(lockedTargets.Select(t => t.Identity));
        gone.UnionWith(run.DeletedEntities);
        gone.UnionWith(candidates.Keys);
        references?.KeepReferenced(candidates, gone, kept);

        foreach (var target in lockedTargets)
        {
            if (!await EraseAsync(repository, session, target, tenantOwned: false, result, run).ConfigureAwait(false))
            {
                gone.Remove(target.Identity);
                references?.KeepReferenced(candidates, gone, kept);
            }
        }

        foreach (var target in candidates.Values.ToList())
        {
            if (!candidates.ContainsKey(target.Identity))
            {
                continue; // kept after a failed erase of a neighbour
            }

            // Out of the candidates either way, so a later re-check never moves an erased entity into TenantOwnedKept.
            candidates.Remove(target.Identity);
            if (!await EraseAsync(repository, session, target, tenantOwned: true, result, run).ConfigureAwait(false))
            {
                gone.Remove(target.Identity);
                kept.Add(ToKeptEntity(target.Key, target.CkTypeId, target.Entity, BlueprintTenantOwnedKeptReason.EraseFailed));
                references?.KeepReferenced(candidates, gone, kept);
            }
        }

        result.TenantOwnedKept.AddRange(kept);
        if (kept.Count > 0)
        {
            result.Warnings.Add(
                $"{kept.Count} tenant-owned seed entities of '{blueprintId.FullName}' are kept (TenantOwnedKept): " +
                string.Join(", ", kept.Select(k => $"{k.CkTypeId}/{k.Key} ({k.Reason})")));
        }
    }

    /// <summary>
    /// AB#8966: whether an uninstall may erase a held tenant-owned seed entity. <c>null</c>: unedited - it equals the seed
    /// of the installed version (the comparison of the AB#8778 update rule, plus the TenantOwned attributes, which hold the
    /// content a tenant edits; the same well-known name and the same rtId). Anything that cannot be decided keeps the
    /// entity.
    /// </summary>
    private BlueprintTenantOwnedKeptReason? ClassifyTenantOwnedForUninstall(
        string tenantId, CkTypeGraph? ckType, RtCkId<CkTypeId> ckTypeId, string key, RtEntityTcDto seed, RtEntity held)
    {
        // The values of another type cannot be compared with the seed, and what only that type has would go unseen.
        if (ckType == null || !IsStoredAs(held, ckTypeId))
        {
            return BlueprintTenantOwnedKeptReason.NotComparable;
        }

        var sameRtId = seed.RtId.Equals(OctoObjectId.Empty) || held.RtId.Equals(seed.RtId);
        // A name the tenant added, changed or removed is an edit; no name on either side is the same name.
        var sameName = string.Equals(held.RtWellKnownName ?? string.Empty, seed.RtWellKnownName ?? string.Empty,
            StringComparison.Ordinal);
        if (!sameRtId || !sameName)
        {
            return BlueprintTenantOwnedKeptReason.Edited;
        }

        try
        {
            // TenantOwned attributes count here (the content the tenant edits); RuntimeState and Secret do not.
            return BlueprintEntityComparer.Compare(seed, held, ckType,
                    v => ImportRtModelCommand.ToTransportValue(_ckCacheService, tenantId, v),
                    enumId => _ckCacheService.TryGetCkEnum(tenantId, enumId, out var e) ? e : null,
                    recordId => _ckCacheService.TryGetRtCkRecord(tenantId, recordId, out var r) ? r : null,
                    includeTenantOwned: true).Count == 0
                ? null
                : BlueprintTenantOwnedKeptReason.Edited;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not compare tenant-owned entity {CkTypeId}/{Key} with its seed", ckTypeId, key);
            return BlueprintTenantOwnedKeptReason.NotComparable;
        }
    }

    /// <summary>
    /// AB#8966: the associations of the uninstall candidates and the rules that keep a candidate. For each association of a
    /// candidate whose other end stays in the tenant (not erased in this uninstall):
    /// <list type="bullet">
    /// <item>
    /// The other end is an entity of this blueprint's seed: an association the seed declares between its own entities never
    /// keeps the candidate (no propagation along, e.g., links between pages) - unless the candidate is a seeded child of
    /// the kept entity: the seed declares a to-one association from the candidate to it (a version of its page), or the
    /// to-one parent of a kept entity: the seed declares a to-one association from the kept entity to the candidate (a
    /// kept version keeps its page, so its to-one association never points to an erased entity). The candidate is then
    /// kept as <see cref="BlueprintTenantOwnedKeptReason.Referenced" /> with it; this repeats up and down along to-one
    /// roles only. An association the seed does not declare (the tenant linked two seed entities) keeps the candidate as
    /// Referenced.
    /// </item>
    /// <item>
    /// The other end lies outside the seed (an entity the tenant created, of another blueprint, a system entity): the
    /// candidate's own seed-declared link to it never keeps it. An entity that attaches itself to the candidate through a
    /// to-one association (a tenant-authored version of a seeded page) is an edit of the candidate:
    /// <see cref="BlueprintTenantOwnedKeptReason.Edited" />. Any other association is a direct reference:
    /// <see cref="BlueprintTenantOwnedKeptReason.Referenced" />.
    /// </item>
    /// </list>
    /// Erasing a candidate removes its associations, so the seed-internal links to an erased entity go with it.
    /// <para>
    /// Matching an association end to an entity: by rtId and a CK type that can be the same, because the stored type of an
    /// association end need not be spelled like the seed's (a resolved model version, or missing): see
    /// <c>SameEntity</c>. An rtId that the entities of this uninstall carry under more than one CK type (seeds reuse an rtId
    /// across types) needs the exact type. When that cannot decide, the candidate is kept. A to-one role that cannot be
    /// resolved counts as to-one for a seeded child (kept) and as not to-one for an attachment (Referenced instead of
    /// Edited) - both keep the candidate.
    /// </para>
    /// </summary>
    private sealed class UninstallReferences
    {
        private readonly Dictionary<UninstallEntityKey, List<RtAssociation>> _byCandidate;
        private readonly HashSet<(OctoObjectId Origin, OctoObjectId Target, string Role)> _seedDeclared;
        private readonly HashSet<(UninstallEntityKey Origin, UninstallEntityKey Target, string Role)> _seedDeclaredTyped;
        private readonly HashSet<UninstallEntityKey> _adoptedIdentities;
        private readonly HashSet<UninstallEntityKey> _seedIdentities;
        private readonly HashSet<OctoObjectId> _seedRtIds;
        private readonly HashSet<OctoObjectId> _ambiguousRtIds;
        private readonly Func<RtCkId<CkTypeId>?, RtCkId<CkAssociationRoleId>?, bool?> _isToOne;

        private UninstallReferences(Dictionary<UninstallEntityKey, List<RtAssociation>> byCandidate,
            RtModelRootTcDto seedRoot, HashSet<UninstallEntityKey> seedIdentities, HashSet<UninstallEntityKey> adoptedIdentities,
            HashSet<OctoObjectId> ambiguousRtIds, Func<RtCkId<CkTypeId>?, RtCkId<CkAssociationRoleId>?, bool?> isToOne)
        {
            _byCandidate = byCandidate;
            _seedIdentities = seedIdentities;
            _adoptedIdentities = adoptedIdentities;
            _seedRtIds = [..seedIdentities.Select(k => k.RtId)];
            _ambiguousRtIds = ambiguousRtIds;
            _isToOne = isToOne;
            _seedDeclared = [];
            _seedDeclaredTyped = [];
            foreach (var seed in seedRoot.Entities)
            {
                foreach (var association in seed.Associations ?? [])
                {
                    var role = RoleName(association.RoleId);
                    _seedDeclared.Add((seed.RtId, association.TargetRtId, role));
                    _seedDeclaredTyped.Add((UninstallEntityKey.Of(seed.CkTypeId, seed.RtId),
                        UninstallEntityKey.Of(association.TargetCkTypeId, association.TargetRtId), role));
                }
            }
        }

        /// <summary>
        /// Reads the associations of the candidates. <c>knownEntities</c>: every entity identity of this uninstall (seed,
        /// held, locked, candidates, erased earlier in the cascade); an rtId among them under more than one CK type is
        /// matched by type as well. <c>isToOne</c>: whether a role is to-one outbound from an origin CK type.
        /// </summary>
        public static async Task<UninstallReferences> LoadAsync(IRuntimeRepository repository, IOctoSession session,
            RtModelRootTcDto seedRoot, HashSet<UninstallEntityKey> seedIdentities, HashSet<UninstallEntityKey> adoptedIdentities,
            IReadOnlyCollection<UninstallCandidate> candidates, IEnumerable<UninstallEntityKey> knownEntities,
            Func<RtCkId<CkTypeId>?, RtCkId<CkAssociationRoleId>?, bool?> isToOne)
        {
            var requested = candidates.ToDictionary(c => c.Identity, c => new RtEntityId(c.CkTypeId, c.Entity.RtId));
            var associationSet = await repository.GetRtAssociationsAsync(session, requested.Values.ToList(),
                    RtAssociationExtendedQueryOptions.Create(GraphDirections.Any))
                .ConfigureAwait(false);

            // Bucketed by the entity id the query was made for, never by the stored type of an association end.
            var byCandidate = new Dictionary<UninstallEntityKey, List<RtAssociation>>();
            foreach (var (requestedId, associations) in associationSet)
            {
                var key = UninstallEntityKey.Of(requestedId.CkTypeId, requestedId.RtId);
                if (!byCandidate.TryGetValue(key, out var list))
                {
                    byCandidate[key] = list = [];
                }

                list.AddRange(associations.Items.Where(a => list.All(l => !l.AssociationId.Equals(a.AssociationId))));
            }

            var ambiguous = knownEntities
                .GroupBy(k => k.RtId)
                .Where(g => g.Select(k => k.CkTypeId).Distinct(StringComparer.Ordinal).Count() > 1)
                .Select(g => g.Key)
                .ToHashSet();

            return new UninstallReferences(byCandidate, seedRoot, seedIdentities, adoptedIdentities, ambiguous, isToOne);
        }

        /// <summary>
        /// Moves every candidate the rules keep into <paramref name="kept" />, until no candidate changes (keeping an entity
        /// keeps its seeded children). <paramref name="gone" />: the entities erased or still to be erased in this run.
        /// </summary>
        public void KeepReferenced(Dictionary<UninstallEntityKey, UninstallCandidate> candidates,
            HashSet<UninstallEntityKey> gone, List<BlueprintTenantOwnedKeptEntity> kept)
        {
            bool changed;
            do
            {
                changed = false;
                foreach (var candidate in candidates.Values.ToList())
                {
                    var self = candidate.Identity;
                    var referencedBy = new SortedSet<string>(StringComparer.Ordinal);
                    var attachedBy = new SortedSet<string>(StringComparer.Ordinal);
                    foreach (var association in _byCandidate.GetValueOrDefault(self) ?? [])
                    {
                        var origin = UninstallEntityKey.Of(association.OriginCkTypeId, association.OriginRtId);
                        var target = UninstallEntityKey.Of(association.TargetCkTypeId, association.TargetRtId);
                        var selfIsOrigin = IsSelf(origin, self) && !(IsSelf(target, self) && origin.CkTypeId != self.CkTypeId);
                        var other = selfIsOrigin ? target : origin;
                        if (IsSelf(other, self) || IsGone(other, gone))
                        {
                            continue; // a link to itself, or to an entity erased in this uninstall as well
                        }

                        var otherId = other.RtId.ToString() ?? string.Empty;
                        var role = RoleName(association.AssociationRoleId);
                        var declared = selfIsOrigin ? IsSeedDeclared(self, other, role) : IsSeedDeclared(other, self, role);
                        if (_ambiguousRtIds.Contains(other.RtId) && !_seedIdentities.Contains(other))
                        {
                            referencedBy.Add(otherId); // cannot tell which entity this end is: keep
                            continue;
                        }

                        if (IsInSeed(other) && !_adoptedIdentities.Any(a => SameEntity(other, a)))
                        {
                            if (!declared)
                            {
                                referencedBy.Add(otherId); // the tenant linked two seed entities
                            }
                            else if (selfIsOrigin && _isToOne(candidate.CkTypeId, association.AssociationRoleId) != false)
                            {
                                // A seeded child of an entity that stays; a role that cannot be resolved counts as one.
                                referencedBy.Add(otherId);
                            }
                            else if (!selfIsOrigin && _isToOne(association.OriginCkTypeId, association.AssociationRoleId) != false)
                            {
                                // The to-one parent of an entity that stays (a kept version keeps its page), so the kept
                                // entity's to-one association never points to an erased entity. Upward only along to-one roles.
                                referencedBy.Add(otherId);
                            }

                            continue; // otherwise a link the seed declares between its own entities: no propagation
                        }

                        if (selfIsOrigin && declared)
                        {
                            continue; // the candidate's own blueprint-seeded link out of the blueprint; erased with it
                        }

                        if (!selfIsOrigin && _isToOne(association.OriginCkTypeId, association.AssociationRoleId) == true)
                        {
                            attachedBy.Add(otherId); // an entity outside the seed attached itself: an edit
                        }
                        else
                        {
                            referencedBy.Add(otherId); // a direct reference from outside the blueprint
                        }
                    }

                    if (referencedBy.Count == 0 && attachedBy.Count == 0)
                    {
                        continue;
                    }

                    candidates.Remove(self);
                    gone.Remove(self);
                    var keptEntity = ToKeptEntity(candidate.Key, candidate.CkTypeId, candidate.Entity,
                        attachedBy.Count > 0 ? BlueprintTenantOwnedKeptReason.Edited : BlueprintTenantOwnedKeptReason.Referenced);
                    keptEntity.ReferencedBy.AddRange(attachedBy.Union(referencedBy, StringComparer.Ordinal).Order(StringComparer.Ordinal));
                    kept.Add(keptEntity);
                    changed = true;
                }
            } while (changed);
        }

        private bool IsSelf(UninstallEntityKey end, UninstallEntityKey self) => SameEntity(end, self);

        /// <summary>Gone only when certain: same rtId and a CK type that can be the same (see <see cref="SameEntity" />).</summary>
        private bool IsGone(UninstallEntityKey end, HashSet<UninstallEntityKey> gone) =>
            gone.Contains(end) || gone.Any(g => SameEntity(end, g));

        /// <summary>
        /// Whether an association end names this entity. The same rtId, and: for an rtId the uninstall carries under several
        /// CK types the exact type; otherwise a type that can be the same spelled differently - equal, missing on one side, or
        /// the same type name after the model (a resolved model version). An end of another type name with the same rtId
        /// (an entity outside the uninstall) is a different entity, so the candidate is kept.
        /// </summary>
        private bool SameEntity(UninstallEntityKey end, UninstallEntityKey entity)
        {
            if (!end.RtId.Equals(entity.RtId))
            {
                return false;
            }

            if (end.CkTypeId == entity.CkTypeId)
            {
                return true;
            }

            if (_ambiguousRtIds.Contains(entity.RtId))
            {
                return false;
            }

            return end.CkTypeId.Length == 0 || entity.CkTypeId.Length == 0
                                            || string.Equals(TypeName(end.CkTypeId), TypeName(entity.CkTypeId), StringComparison.Ordinal);
        }

        private static string TypeName(string ckTypeId) => ckTypeId[(ckTypeId.LastIndexOf('/') + 1)..];

        /// <summary>
        /// Whether an association end is an entity of this seed: matched like any end (<see cref="SameEntity" />), so an
        /// external entity that only shares an rtId with a seed entity of another type is outside.
        /// </summary>
        private bool IsInSeed(UninstallEntityKey end) =>
            _seedIdentities.Contains(end) || (_seedRtIds.Contains(end.RtId) && _seedIdentities.Any(k => SameEntity(end, k)));

        /// <summary>Whether the seed declares this association: same origin, target and role (role without model version).</summary>
        private bool IsSeedDeclared(UninstallEntityKey origin, UninstallEntityKey target, string role) =>
            _ambiguousRtIds.Contains(origin.RtId) || _ambiguousRtIds.Contains(target.RtId)
                ? _seedDeclaredTyped.Contains((origin, target, role))
                : _seedDeclared.Contains((origin.RtId, target.RtId, role));

        /// <summary>A role id without the model version ("System.Ai-4.7.0/VersionOf" and "System.Ai/VersionOf" are one role).</summary>
        private static string RoleName(RtCkId<CkAssociationRoleId>? roleId) =>
            roleId == null ? string.Empty : $"{ModelName(roleId.ModelId)}/{roleId.ElementId}";
    }

    /// <returns><c>false</c> when the erase failed (reported as a warning); the entity then stays.</returns>
    private async Task<bool> EraseAsync(IRuntimeRepository repository, IOctoSession session, UninstallCandidate target,
        bool tenantOwned, BlueprintUninstallResult result, UninstallRun run)
    {
        if (!run.DryRun)
        {
            try
            {
                await repository.DeleteOneRtEntityByRtIdAsync(
                    session, target.Entity.CkTypeId ?? target.CkTypeId, target.Entity.RtId, DeleteOptions.Erase)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                result.Warnings.Add(
                    $"Failed to delete entity '{target.Key}' ({target.CkTypeId}): {ex.Message}");
                return false;
            }
        }

        run.DeletedEntities.Add(target.Identity);
        result.EntitiesDeleted++;
        result.DeletedEntities.Add(new BlueprintUninstallDeletedEntity
        {
            Key = target.Key,
            CkTypeId = target.CkTypeId.ToString(),
            EntityId = target.Entity.RtId.ToString(),
            WellKnownName = target.Entity.RtWellKnownName,
            TenantOwned = tenantOwned
        });
        return true;
    }

    /// <summary>
    /// AB#8966: whether <paramref name="roleId" /> is a to-one association out of <paramref name="originType" />;
    /// <c>null</c> when the type or the role cannot be resolved. A role is matched by its id or, when the stored id carries
    /// another model spelling (a model version), by model name and role name.
    /// </summary>
    private bool? IsToOneOutbound(string tenantId, RtCkId<CkTypeId>? originType, RtCkId<CkAssociationRoleId>? roleId)
    {
        if (originType == null || roleId == null
            || !_ckCacheService.TryGetRtCkType(tenantId, originType, out var ckTypeGraph) || ckTypeGraph == null)
        {
            return null;
        }

        var outbound = ckTypeGraph.Associations.Out.All;
        var association = outbound.FirstOrDefault(a => a.CkRoleId.ToRtCkId() == roleId)
                          ?? outbound.FirstOrDefault(a => SameRoleName(a.CkRoleId.ToRtCkId(), roleId));
        return association == null
            ? null
            : association.Multiplicity is MultiplicitiesDto.One or MultiplicitiesDto.ZeroOrOne;
    }

    private static bool SameRoleName(RtCkId<CkAssociationRoleId> a, RtCkId<CkAssociationRoleId> b) =>
        string.Equals(ModelName(a.ModelId), ModelName(b.ModelId), StringComparison.Ordinal)
        && string.Equals(a.ElementId.ToString(), b.ElementId.ToString(), StringComparison.Ordinal);

    /// <summary>The model id without a version suffix ("System.Ai-4.7.0" → "System.Ai").</summary>
    private static string ModelName(string? modelId)
    {
        if (string.IsNullOrEmpty(modelId))
        {
            return string.Empty;
        }

        var dash = modelId.LastIndexOf('-');
        return dash > 0 && dash + 1 < modelId.Length && char.IsDigit(modelId[dash + 1]) ? modelId[..dash] : modelId;
    }

    private static BlueprintTenantOwnedKeptEntity ToKeptEntity(string key, RtCkId<CkTypeId> ckTypeId, RtEntity held,
        BlueprintTenantOwnedKeptReason reason) => new()
    {
        Key = key,
        CkTypeId = ckTypeId.ToString(),
        EntityId = held.RtId.ToString(),
        WellKnownName = held.RtWellKnownName,
        Reason = reason
    };

    /// <summary>
    /// AB#7991: activates the archives in <paramref name="candidates" /> that the seed import created (and the blueprint
    /// did not opt out of) and queues the backfill of the new rollups. Archives that existed before are listed, never
    /// touched. An unexpected failure is logged and reported as a warning; it never fails the blueprint operation,
    /// because the seed is already committed.
    /// </summary>
    private async Task<IReadOnlyList<BlueprintArchiveActivation>> ActivateNewArchivesAsync(
        string tenantId,
        IReadOnlyList<BlueprintArchiveCandidate> candidates,
        Action<string> warn,
        CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            return [];
        }

        try
        {
            return await _archiveActivator.ActivateAsync(tenantId, candidates, warn, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Archive activation after the seed import failed for tenant {TenantId}", tenantId);
            warn($"The archives of the blueprint could not be activated: {ex.Message}. Activate them manually.");
            return [];
        }
    }

    /// <summary>AB#7991: one-line summary of the archive activations for the operation messages.</summary>
    internal static string DescribeArchiveActivations(IReadOnlyList<BlueprintArchiveActivation> activations)
    {
        int Count(BlueprintArchiveActivationOutcome outcome) => activations.Count(a => a.Outcome == outcome);
        var queued = activations.Where(a => a.Backfill == BlueprintRollupBackfillOutcome.Queued).ToList();
        var text = $"Archives: {Count(BlueprintArchiveActivationOutcome.Activated)} activated, " +
                   $"{Count(BlueprintArchiveActivationOutcome.SkippedPreExisting)} already present, " +
                   $"{Count(BlueprintArchiveActivationOutcome.SkippedOptOut)} opted out, " +
                   $"{Count(BlueprintArchiveActivationOutcome.SkippedStreamDataDisabled)} skipped (stream data off), " +
                   $"{Count(BlueprintArchiveActivationOutcome.Failed)} failed; " +
                   $"{queued.Count} rollup backfill(s) queued";
        return queued.Count == 0
            ? text
            : $"{text} ({string.Join(", ", queued.Select(a => $"{a.WellKnownName ?? a.ArchiveRtId}: job {a.BackfillJobRtId}"))})";
    }

    /// <summary>
    /// AB#9651: records the seed edges the import of <paramref name="blueprintId" /> dropped because an end did not exist
    /// yet, writes every deferred edge of the tenant whose ends exist now (also edges of other blueprints - e.g. the
    /// pipelines of an installed blueprint once the service-managed System.Communication seed brought the Mesh Adapter)
    /// and reports both. Never fails the apply: an error is logged and reported as a warning.
    /// </summary>
    private async Task ProcessDeferredSeedAssociationsAsync(IImportRtModelCommand importCommand, string tenantId,
        IRuntimeRepository repository,
        BlueprintId blueprintId, IReadOnlyCollection<OctoObjectId> importedEntityIds,
        Action<MessageLevel, int, string> report, CancellationToken cancellationToken)
    {
        try
        {
            var store = new DeferredSeedAssociations(repository, _ckCacheService, _logger);
            var outcome = await store.ProcessAsync(blueprintId, importCommand.SkippedAssociations,
                    importedEntityIds,
                    async name => await _installations.GetByBlueprintNameAsync(tenantId, name, cancellationToken)
                        .ConfigureAwait(false) != null,
                    cancellationToken)
                .ConfigureAwait(false);

            if (outcome.DeferredForCurrent > 0)
            {
                report(MessageLevel.Warning, 73,
                    $"{outcome.DeferredForCurrent} association edge(s) of the seed point at entities the tenant does not " +
                    "hold yet; they are kept and written as soon as both ends exist (for example once Communication is " +
                    $"enabled for the tenant). Waiting: {string.Join("; ", outcome.DeferredSamples)}");
                _logger.LogInformation(
                    "Deferred {Count} seed association edge(s) of blueprint {BlueprintId} in tenant {TenantId} until both ends exist",
                    outcome.DeferredForCurrent, blueprintId, tenantId);
            }

            if (outcome.NotDeferrable > 0)
            {
                report(MessageLevel.Warning, 73,
                    $"{outcome.NotDeferrable} association edge(s) of the seed were not written because an end does not " +
                    "exist, and are not kept (they carry attributes or belong to an identity role); apply the blueprint " +
                    "again once both ends exist");
            }

            if (outcome.Applied > 0)
            {
                report(MessageLevel.Info, 74,
                    $"Wrote {outcome.Applied} deferred association edge(s) now that both ends exist: " +
                    string.Join(", ", outcome.AppliedByBlueprint.Select(kv => $"{kv.Key} ({kv.Value})")));
            }

            if (outcome.Dropped > 0)
            {
                report(MessageLevel.Warning, 75,
                    $"{outcome.Dropped} deferred association edge(s) or store entries were given up: {string.Join("; ", outcome.DroppedSamples)}");
                _logger.LogWarning(
                    "Gave up {Count} deferred seed association edge(s) in tenant {TenantId}: {Samples}",
                    outcome.Dropped, tenantId, string.Join("; ", outcome.DroppedSamples));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Deferred seed association edges of blueprint {BlueprintId} in tenant {TenantId} could not be processed",
                blueprintId, tenantId);
            report(MessageLevel.Warning, 73,
                $"The association edges of the seed that point at entities the tenant does not hold yet could not be kept: {ex.Message}");
        }
    }

    /// <summary>AB#9651: forgets the deferred seed edges of an uninstalled blueprint (best effort).</summary>
    private async Task RemoveDeferredSeedAssociationsAsync(string tenantId, string blueprintName,
        CancellationToken cancellationToken)
    {
        try
        {
            var repository = await _runtimeRepositoryProvider.GetRepositoryAsync(tenantId, cancellationToken)
                .ConfigureAwait(false);
            if (repository == null)
            {
                return;
            }

            var removed = await new DeferredSeedAssociations(repository, _ckCacheService, _logger)
                .RemoveBlueprintAsync(blueprintName, cancellationToken).ConfigureAwait(false);
            if (removed > 0)
            {
                _logger.LogInformation(
                    "Removed {Count} deferred seed association edge(s) of uninstalled blueprint {BlueprintName} in tenant {TenantId}",
                    removed, blueprintName, tenantId);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Deferred seed association edges of uninstalled blueprint {BlueprintName} in tenant {TenantId} could not be removed; the next blueprint apply drops them",
                blueprintName, tenantId);
        }
    }

    /// <summary>
    /// Imports the seed-data file (if any) of one blueprint in an install
    /// order. Returns the number of entities written. On error, errors are
    /// pushed onto <paramref name="operationResult"/> and the caller treats
    /// the whole apply as failed.
    /// </summary>
    private async Task<int> ApplySeedDataForBlueprintAsync(
        string tenantId,
        BlueprintMetaRootDto blueprint,
        IReadOnlyDictionary<string, string> variables,
        OperationResult operationResult,
        List<string> appliedSeedDataFiles,
        BlueprintId? previousVersion,
        List<BlueprintArchiveCandidate> archiveCandidates,
        SnapshotPlan? snapshot,
        CancellationToken cancellationToken)
    {
        var seedDataPaths = BlueprintSeedData.ResolvePaths(blueprint);
        if (seedDataPaths.Count == 0)
        {
            return 0;
        }

        // Every log line of this seed apply (also the import command's) carries the tenant and the blueprint.
        using var logScope = BeginApplyLogScope(tenantId, blueprint.BlueprintId);
        var importCommand = _importRtModelCommandFactory();

        try
        {
            var repository = await _runtimeRepositoryProvider
                .GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
            if (repository == null)
            {
                operationResult.AddMessage(new OperationMessage(
                    MessageLevel.Error, SeedDataDescription(blueprint), 22,
                    $"No runtime repository available for tenant {tenantId}"));
                return 0;
            }

            // All declared seed files are merged into one model and imported in a single call.
            // Importing them one by one would flush entities and associations per file, and an
            // association pointing at an entity declared in a later file would be dropped as
            // dangling (see ImportRtModelCommand.FilterDanglingAssociationsAsync) — which is what
            // makes the split order-independent (AB#4758).
            var loadedFiles = new List<string>();
            var seedRoot = await LoadAndTagSeedAsync(blueprint.BlueprintId, seedDataPaths, variables,
                    operationResult, loadedFiles, cancellationToken)
                .ConfigureAwait(false);
            if (seedRoot == null)
            {
                return 0;
            }

            // AB#7991: stream data off - the System.StreamData model is not installed, so its entities (the archives) can
            // not be imported. They are left out and reported; the rest of the seed is applied.
            var skippedStreamDataArchives = new List<BlueprintArchiveCandidate>();
            if (BlueprintStreamDataGate.ContainsStreamData(seedRoot.Dependencies, seedRoot.Entities)
                && await _archiveActivator.IsStreamDataOffAsync(tenantId, cancellationToken).ConfigureAwait(false))
            {
                seedRoot.Dependencies = BlueprintStreamDataGate.WithoutStreamDataModel(seedRoot.Dependencies);
                skippedStreamDataArchives = BlueprintStreamDataGate.RemoveStreamDataEntities(
                    seedRoot.Entities, blueprint.BlueprintId);
            }

            // Runtime-state attributes (deployment/communication status, sync counters,
            // stream-data Archive.Status, …) are preserved automatically inside the Upsert
            // import path (ImportRtModelCommand.PreserveRuntimeStateAttributesAsync), so a
            // blueprint version bump can no longer reset them to the seed default on an
            // already-existing entity. Fresh tenants and new entities are no-ops. This is
            // shared with the plain ImportRt path (AB#4582 / AB#4589).
            // AB#6383: tenant-owned seed entities (rtBlueprintLocked: false) are created once. A
            // re-apply (--force, or an install over another version) leaves the ones the tenant holds
            // alone and does not bring back the ones it deleted. AB#8778: an install over another
            // version writes the new seed content into the held ones the tenant never edited.
            var tenantOwnedStamps = await ExcludeTenantOwnedFromSeedAsync(
                    tenantId, repository, seedRoot, blueprint.BlueprintId, previousVersion, variables, operationResult,
                    cancellationToken)
                .ConfigureAwait(false);

            // AB#7121: a seed never runs a CK method, so it must not create a new entity of a type whose
            // method replaces the generic create. Refused before anything of this blueprint is written.
            var createRefusals = await BlueprintGenericCreateGuard
                .FindRefusalsAsync(_ckCacheService, repository, seedRoot.Entities).ConfigureAwait(false);
            if (createRefusals.Count > 0)
            {
                foreach (var refusal in createRefusals)
                {
                    operationResult.AddMessage(refusal);
                }

                _logger.LogWarning(
                    "Seed data of blueprint {BlueprintId} refused: {Count} new entity(ies) of types whose method replaces the generic create",
                    blueprint.BlueprintId, createRefusals.Count);
                return 0;
            }

            // an identity edge (role assignment, membership, ...) whose target does not exist would be dropped
            // and never deferred, leaving e.g. a client without its roles. Refused before anything of this blueprint is
            // written.
            var identityEdgeRefusals = await BlueprintIdentityEdgeGuard
                .FindMissingTargetsAsync(repository, seedRoot.Entities).ConfigureAwait(false);
            if (identityEdgeRefusals.Count > 0)
            {
                foreach (var refusal in identityEdgeRefusals)
                {
                    operationResult.AddMessage(refusal);
                }

                _logger.LogWarning(
                    "Seed data of blueprint {BlueprintId} refused: {Count} identity association edge(s) point at entities " +
                    "that exist neither in the seed nor in tenant {TenantId}",
                    blueprint.BlueprintId, identityEdgeRefusals.Count, tenantId);
                return 0;
            }

            // AB#7991: record which archives of the seed the tenant does not hold yet; only those are activated.
            var archiveWarnings = new List<string>();
            var seedArchives = await BlueprintArchiveActivator.CollectAsync(repository, seedRoot.Entities,
                    ckTypeId => ArchiveDefinitionGuard.IsArchive(_ckCacheService, tenantId, ckTypeId, out _),
                    blueprint, archiveWarnings)
                .ConfigureAwait(false);
            foreach (var warning in archiveWarnings)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Warning, SeedDataDescription(blueprint), 71,
                    warning));
            }

            await CompleteSnapshotAsync(repository, snapshot,
                ToSnapshotInput(seedRoot.Entities, tenantOwnedStamps, blueprint.BlueprintId), cancellationToken)
                .ConfigureAwait(false);

            var typeChanges = previousVersion == null
                ? []
                : await FindTypeChangesAsync(repository, tenantId, seedRoot.Entities).ConfigureAwait(false);
            await ImportWithTypeChangesAsync(repository, tenantId, typeChanges,
                () => importCommand.ImportModelAsync(
                    repository, seedRoot, ImportStrategy.Upsert, cancellationToken)).ConfigureAwait(false);
            archiveCandidates.AddRange(seedArchives);

            // AB#9651: seed edges to entities the tenant does not hold yet are kept and written once both ends exist.
            await ProcessDeferredSeedAssociationsAsync(importCommand, tenantId, repository, blueprint.BlueprintId,
                    seedRoot.Entities.Select(e => e.RtId).ToList(),
                    (level, code, text) => operationResult.AddMessage(
                        new OperationMessage(level, SeedDataDescription(blueprint), code, text)),
                    cancellationToken)
                .ConfigureAwait(false);
            archiveCandidates.AddRange(skippedStreamDataArchives);

            // AB#7997: columns the seed added to activated archives (an addition that failed throws above).
            foreach (var addition in importCommand.ArchiveColumnAdditions)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Info, SeedDataDescription(blueprint), 21,
                    $"Added {(addition.IsComputed ? "computed" : "ingested")} column '{addition.Column}' to activated archive " +
                    $"{addition.ArchiveRtId}{(addition.BackfillJobRtId is { } job ? $" (backfill job {job})" : string.Empty)}"));
            }

            // AB#8255: computed columns whose seed formula differs from the live one run a versioned change with backfill.
            foreach (var change in importCommand.ArchiveFormulaChanges)
            {
                operationResult.AddMessage(new OperationMessage(MessageLevel.Info, SeedDataDescription(blueprint), 21,
                    DescribeFormulaChange(change)));
            }

            if (tenantOwnedStamps.Count > 0)
            {
                foreach (var error in await StampTenantOwnedEntitiesAsync(
                                 repository, blueprint.BlueprintId, tenantOwnedStamps, continueOnError: false)
                             .ConfigureAwait(false))
                {
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Error, SeedDataDescription(blueprint), 21, error));
                }
            }

            appliedSeedDataFiles.AddRange(loadedFiles);
            return seedRoot.Entities.Count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error applying seed data for blueprint {BlueprintId}",
                blueprint.BlueprintId);
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error, SeedDataDescription(blueprint), 21,
                $"Error applying seed data: {ex.Message}"));
            return 0;
        }
    }

    /// <summary>
    /// AB#6383: takes the tenant-owned entities (<c>rtBlueprintLocked: false</c> in the seed) out of
    /// <paramref name="seedRoot" /> that must not be written - the ones the tenant holds, the ones it
    /// deleted (key in the seed of <paramref name="previousVersion" />) and, when that seed cannot be
    /// read, every absent one - and reports each group as a message. What stays in the seed is created
    /// once. Returns the held entities whose blueprint stamp is to be refreshed after the import.
    /// </summary>
    private async Task<List<(RtCkId<CkTypeId> CkTypeId, RtEntity Entity)>> ExcludeTenantOwnedFromSeedAsync(
        string tenantId,
        IRuntimeRepository repository,
        RtModelRootTcDto seedRoot,
        BlueprintId blueprintId,
        BlueprintId? previousVersion,
        IReadOnlyDictionary<string, string> variables,
        OperationResult operationResult,
        CancellationToken cancellationToken)
    {
        var stamps = new List<(RtCkId<CkTypeId>, RtEntity)>();
        var tenantOwned = seedRoot.Entities.Where(IsTenantOwnedSeed).ToList();
        if (tenantOwned.Count == 0)
        {
            return stamps;
        }

        var previous = PreviousSeedKeys.For(previousVersion,
            () => LoadPreviousSeedKeysAsync(previousVersion!, variables, cancellationToken));
        var seedIdentities = new SeedIdentities(seedRoot.Entities, (a, b) => ShareACollection(tenantId, a, b));
        var session = await repository.GetSessionAsync().ConfigureAwait(false);
        var held = new List<string>();
        var deleted = new List<string>();
        var undecidable = new List<string>();
        var refreshed = new List<string>();
        var updateAvailable = new List<string>();

        foreach (var typeGroup in tenantOwned.GroupBy(e => e.CkTypeId))
        {
            var ckTypeId = typeGroup.Key;
            _ckCacheService.TryGetRtCkType(tenantId, ckTypeId, out var ckTypeGraph);
            Dictionary<string, RtEntity> tenantByKey = [];
            var tenantReadable = true;
            try
            {
                var (tenantEntities, _) = await ReadStoredEntitiesAsync(repository, session, tenantId, ckTypeId, typeGroup)
                    .ConfigureAwait(false);
                tenantByKey = IndexByKey(tenantEntities, ckTypeId, seedIdentities);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not query tenant entities of type {CkTypeId}", ckTypeId);
                tenantReadable = false;
            }

            foreach (var seed in typeGroup)
            {
                var key = seed.RtWellKnownName
                    ?? (seed.RtId.Equals(OctoObjectId.Empty) ? null : seed.RtId.ToString());
                if (string.IsNullOrEmpty(key))
                {
                    continue; // no identity to match on: created as before
                }

                var label = $"{ckTypeId}/{key}";
                if (!tenantReadable)
                {
                    seedRoot.Entities.Remove(seed);
                    undecidable.Add(label);
                    continue;
                }

                var heldEntity = FindTenantEntity(tenantByKey, key, seed);
                if (heldEntity != null)
                {
                    var outcome = await ClassifyHeldTenantOwnedAsync(tenantId, ckTypeGraph, ckTypeId, key, seed,
                            heldEntity, blueprintId, previous)
                        .ConfigureAwait(false);
                    if (outcome == TenantOwnedOutcome.Refresh)
                    {
                        refreshed.Add(label); // stays in the seed: the import writes the new content
                        continue;
                    }

                    if (outcome == TenantOwnedOutcome.UpdateAvailable)
                    {
                        updateAvailable.Add(label);
                    }

                    seedRoot.Entities.Remove(seed);
                    held.Add(label);
                    var source = heldEntity.GetAttributeStringValueOrDefault("RtBlueprintSource");
                    if (source != null && IsSameBlueprintName(source, blueprintId))
                    {
                        stamps.Add((heldEntity.CkTypeId ?? ckTypeId, heldEntity));
                    }
                    continue;
                }

                switch (await previous.ContainsAsync(seed, key, (a, b) => ShareACollection(tenantId, a, b))
                            .ConfigureAwait(false))
                {
                    case true:
                        seedRoot.Entities.Remove(seed);
                        deleted.Add(label);
                        break;
                    case false:
                        break; // new default: created once
                    default:
                        seedRoot.Entities.Remove(seed);
                        undecidable.Add(label);
                        break;
                }
            }
        }

        if (held.Count > 0)
        {
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Info, blueprintId.FullName, 61,
                $"{held.Count} tenant-owned seed entities (rtBlueprintLocked=false) already exist and were left untouched: {string.Join(", ", held)}"));
        }
        if (updateAvailable.Count > 0)
        {
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Info, blueprintId.FullName, 64,
                $"{updateAvailable.Count} of them were edited by the tenant although the seed changed (TenantOwnedUpdateAvailable): {string.Join(", ", updateAvailable)}"));
        }
        if (refreshed.Count > 0)
        {
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Info, blueprintId.FullName, 65,
                $"{refreshed.Count} tenant-owned seed entities were unedited and receive the new seed content (TenantOwnedRefreshed): {string.Join(", ", refreshed)}"));
        }
        if (deleted.Count > 0)
        {
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Info, blueprintId.FullName, 62,
                $"{deleted.Count} tenant-owned seed entities were deleted by the tenant and stay deleted: {string.Join(", ", deleted)}"));
        }
        if (undecidable.Count > 0)
        {
            var reason = previous.Failure ?? "the tenant entities could not be queried";
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Warning, blueprintId.FullName, 63,
                $"{undecidable.Count} tenant-owned seed entities were not created because it cannot be told whether the tenant deleted them ({reason}): {string.Join(", ", undecidable)}"));
        }

        return stamps;
    }

    /// <summary>
    /// Loads every seed-data file a blueprint declares and merges them into one runtime model.
    /// Returns <c>null</c> when the seed could not be loaded completely; diagnostics are pushed onto
    /// <paramref name="operationResult" />. Each successfully loaded file is appended to
    /// <paramref name="loadedFiles" /> (only when the whole seed loaded).
    /// </summary>
    /// <remarks>
    /// A missing file is tolerated as a warning only for the single-file form, which is how the
    /// engine has always behaved. Once a blueprint lists several files (AB#4758) a missing one is an
    /// error: importing the remaining files would leave the tenant with a silently partial seed,
    /// and the caller would still report success. Duplicate <c>rtId</c>s across two files are
    /// rejected for the same reason — one entity would win at random depending on file order.
    /// Duplicates inside a single file keep their historic behaviour (reported by the importer).
    /// The identity of a seed entity is its CK type plus its <c>rtId</c>, not the <c>rtId</c>
    /// alone: entities live in a collection per CK type, associations carry the target type next
    /// to the target id, and existing blueprints do reuse an id across two types. Only a repeat of
    /// the same pair is ambiguous.
    /// </remarks>
    private async Task<RtModelRootTcDto?> LoadAndTagSeedAsync(
        BlueprintId blueprintId,
        IReadOnlyList<string> seedDataPaths,
        IReadOnlyDictionary<string, string> variables,
        OperationResult operationResult,
        ICollection<string>? loadedFiles,
        CancellationToken cancellationToken)
    {
        if (seedDataPaths.Count == 0)
        {
            return null;
        }

        var merged = new RtModelRootTcDto();
        var knownDependencies = new HashSet<string>(StringComparer.Ordinal);
        // (ckTypeId, rtId) -> description of the file that declared it first, to spot cross-file
        // duplicates.
        var rtIdOrigins = new Dictionary<(string CkTypeId, OctoObjectId RtId), string>();
        var loaded = new List<string>(seedDataPaths.Count);
        var hasErrors = false;

        foreach (var seedDataPath in seedDataPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var seedDescription = BlueprintFileDescription(blueprintId, seedDataPath);
            var seedStream = await _blueprintCatalogManager
                .TryOpenBlueprintFileAsync(blueprintId, seedDataPath, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            if (seedStream == null)
            {
                if (seedDataPaths.Count == 1)
                {
                    _logger.LogWarning("Seed data file not found: {Source}", seedDescription);
                    operationResult.AddMessage(new OperationMessage(
                        MessageLevel.Warning, seedDescription, 20, "Seed data file not found"));
                    return null;
                }

                _logger.LogError("Seed data file not found: {Source}", seedDescription);
                operationResult.AddMessage(new OperationMessage(
                    MessageLevel.Error, seedDescription, 20,
                    "Seed data file not found. The blueprint declares several seed data files; "
                    + "importing only some of them would leave the tenant partially seeded"));
                hasErrors = true;
                continue;
            }

            var root = await LoadAndTagSeedAsync(seedStream, seedDescription, blueprintId, variables, operationResult)
                .ConfigureAwait(false);
            if (root == null)
            {
                hasErrors = true;
                continue;
            }

            foreach (var dependency in root.Dependencies)
            {
                if (knownDependencies.Add(dependency.ToString()))
                {
                    merged.Dependencies.Add(dependency);
                }
            }

            foreach (var entity in root.Entities)
            {
                if (!entity.RtId.Equals(OctoObjectId.Empty))
                {
                    var identity = (entity.CkTypeId?.ToString() ?? string.Empty, entity.RtId);
                    if (rtIdOrigins.TryGetValue(identity, out var declaredIn))
                    {
                        if (!string.Equals(declaredIn, seedDescription, StringComparison.Ordinal))
                        {
                            _logger.LogError(
                                "Duplicate entity {CkTypeId}@{RtId} in seed data of {BlueprintId}: declared in {FirstFile} and {SecondFile}",
                                entity.CkTypeId, entity.RtId, blueprintId, declaredIn, seedDescription);
                            operationResult.AddMessage(new OperationMessage(
                                MessageLevel.Error, seedDescription, 24,
                                $"Duplicate entity '{entity.CkTypeId}@{entity.RtId}' — already declared in '{declaredIn}'"));
                            hasErrors = true;
                        }
                    }
                    else
                    {
                        rtIdOrigins[identity] = seedDescription;
                    }
                }

                merged.Entities.Add(entity);
            }

            loaded.Add(seedDescription);
        }

        if (hasErrors)
        {
            return null;
        }

        if (loadedFiles != null)
        {
            foreach (var file in loaded)
            {
                loadedFiles.Add(file);
            }
        }

        return merged;
    }

    /// <summary>
    /// Renders a blueprint's declared seed-data path(s) as one string, for use as the source
    /// reference of an <see cref="OperationMessage" /> that is not tied to a single file.
    /// </summary>
    private static string? SeedDataDescription(BlueprintMetaRootDto blueprint)
    {
        var paths = BlueprintSeedData.ResolvePaths(blueprint);
        return paths.Count == 0 ? null : string.Join(", ", paths);
    }

    /// <summary>
    /// Reads a seed-data YAML stream, deserialises it and stamps the blueprint provenance attributes
    /// on every entity. Returns null and emits errors via <paramref name="operationResult"/> when the
    /// stream cannot be parsed. The stream is disposed by this method.
    /// </summary>
    private async Task<RtModelRootTcDto?> LoadAndTagSeedAsync(
        Stream seedStream,
        string sourceDescription,
        BlueprintId blueprintId,
        IReadOnlyDictionary<string, string> variables,
        OperationResult operationResult)
    {
        try
        {
            await using (seedStream)
            {
                var root = await _rtYamlSerializer
                    .DeserializeAsync(seedStream, sourceDescription, operationResult)
                    .ConfigureAwait(false);

                if (operationResult.HasErrors)
                {
                    return null;
                }

                // Resolve ${variable} placeholders in attribute string values and
                // rtWellKnownName before stamping. Done in-place so the provenance
                // attributes added by StampBlueprintTags can never be substituted.
                BlueprintVariableInterpolator.Interpolate(root, variables, sourceDescription, operationResult);

                StampBlueprintTags(root, blueprintId, DateTime.UtcNow);
                return root;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to deserialise seed data from {Source}", sourceDescription);
            operationResult.AddMessage(new OperationMessage(
                MessageLevel.Error,
                sourceDescription,
                23,
                $"Failed to deserialise seed data: {ex.Message}"));
            return null;
        }
    }

    /// <summary>
    /// Builds a human-readable description for a blueprint-rooted file. Used as the <c>sourceDescription</c>
    /// argument for serializer / parser error reporting.
    /// </summary>
    private static string BlueprintFileDescription(BlueprintId blueprintId, string relativePath)
        => $"{blueprintId.FullName}/{relativePath}";
}
