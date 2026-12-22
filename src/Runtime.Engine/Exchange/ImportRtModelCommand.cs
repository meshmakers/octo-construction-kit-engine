using System.Collections;
using System.Collections.Concurrent;
using System.Text.Json;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Repositories;
using Meshmakers.Octo.Runtime.Engine.Secrets;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using YamlDotNet.Core;

using Meshmakers.Octo.Runtime.Engine.StreamData;

namespace Meshmakers.Octo.Runtime.Engine.Exchange;

internal class ImportRtModelCommand(
    ILogger<ImportRtModelCommand> logger,
    ICkCacheService cacheService,
    IRtYamlSerializer rtYamlSerializer,
    IRtJsonSerializer rtJsonSerializer,
    IRtImportAuditTrail rtImportAuditTrail,
    RtImportOptions importOptions,
    IDataPermissionResolver dataPermissionResolver,
    IAuditEventSink auditEventSink,
    IArchiveLifecycleServiceProvider? archiveLifecycleServiceProvider = null)
    : IImportRtModelCommand
{
    private readonly ConcurrentDictionary<OctoObjectId, byte> _entityImportIds = new();
    private readonly ConcurrentQueue<RtAssociation> _importAssociationQueue = new();

    private readonly ConcurrentQueue<RtEntity> _importEntityQueue = new();

    private readonly ConcurrentQueue<(OctoObjectId RtId, RtCkId<CkTypeId> CkTypeId, IReadOnlyList<string> MissingCkAttributeIds)>
        _mandatoryViolations = new();

    private readonly IRtSerializer _rtYamlSerializer = rtYamlSerializer;
    private readonly ConcurrentQueue<RtImportGuardEntry> _guardEntries = new();

    // AB#8684: creation stamp of the entities an Upsert replaces. The full ReplaceOne writes a new document, so without
    // these an update of an existing entity got the import time as its creation date (every blueprint update looked
    // like a recreation of all seeded entities). Keyed by type and rtId: the stored entity read for one type never stamps
    // an entity of another type that reuses the id.
    private readonly ConcurrentDictionary<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId), (DateTime? CreatedAt, string? CreatedBy)>
        _existingCreation = new();
    private RtImportBlankingPolicy _blankingPolicy = RtImportBlankingPolicy.Keep;
    private IReadOnlyCollection<RtImportBlankingConfirmation>? _confirmedBlankings;

    // AB#8059: true while a user-initiated import (caller path of ImportRt) runs; identity-owned User attributes are then
    // preserved on Upsert like runtime state, independent of the blanking policy.
    private bool _callerImport;
    private RtImportCallerContext? _caller;
    private int _associationsCount;

    // AB#7997: columns the seed adds to activated archives, taken out of the import and added through the archive
    // lifecycle after the commit; and the outcome of each.
    private readonly ConcurrentQueue<(OctoObjectId ArchiveRtId, string? ArchiveName, ArchiveSeedColumn Column)>
        _pendingArchiveColumns = new();
    private readonly List<RtImportArchiveColumnAddition> _archiveColumnAdditions = [];

    // AB#9651: the edges the dangling filter (AB#5005) dropped in the last import; blueprint seeds defer them.
    private readonly List<RtImportSkippedAssociation> _skippedAssociations = [];

    // AB#10499: edge targets of a caller import that are stored as a type outside the named one. They are answered
    // like a missing target: the dangling-edge filter drops the edge (same audit event, same skipped list).
    private readonly HashSet<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)> _edgeTargetsAnsweredAsMissing = [];

    // AB#8255: formula changes the seed declares for computed columns of activated archives, applied as versioned changes
    // with backfill through the archive lifecycle after the commit; and the outcome of each.
    private readonly ConcurrentQueue<(OctoObjectId ArchiveRtId, string? ArchiveName, ArchiveSeedFormulaChange Change)>
        _pendingFormulaChanges = new();
    private readonly List<RtImportComputedFormulaChange> _archiveFormulaChanges = [];
    private IArchiveLifecycleService? _archiveLifecycle;

    // AB#6392: only set while a user-initiated import runs on a tenant with an opted-in policy.
    private ImportBlueprintLockEnforcer? _lockEnforcer;

    // Only set while a user-initiated import runs on a tenant with data policies.
    private ImportDataPolicyEnforcer? _dataPolicyEnforcer;
    private RtImportBlueprintLockSummary _blueprintLockSummary = RtImportBlueprintLockSummary.Empty;

    /// <summary>
    /// The command holds the state of ONE import at a time and is not safe for concurrent imports: a second import
    /// on the same instance resets the queues, the duplicate check, the guard entries and the archive changes of the
    /// one still running. Callers that import for several tenants at the same time therefore take a new instance per
    /// import (the blueprint services resolve one per apply through <c>Func&lt;IImportRtModelCommand&gt;</c>; the tenant
    /// setup on startup applies blueprints to the child tenants in parallel through one blueprint service). That was
    /// chosen over serializing the imports on a shared instance: it keeps the parallel tenant setup, needs no lock and
    /// cannot deadlock, and the results the caller reads after the import (guard entries, skipped edges, archive
    /// changes) stay with that import. Sequential imports on one instance stay supported: every <c>Import*Async</c>
    /// entry point starts from an empty state, so mandatory violations, guard entries and counters of an earlier
    /// import never leak into the next one.
    /// </summary>
    private void ResetImportState()
    {
        _entityImportIds.Clear();
        _mandatoryViolations.Clear();
        _guardEntries.Clear();
        _existingCreation.Clear();
        // A failed import can leave unflushed items behind; they belong to no later import.
        _importEntityQueue.Clear();
        _importAssociationQueue.Clear();
        _associationsCount = 0;
        _pendingArchiveColumns.Clear();
        _archiveColumnAdditions.Clear();
        _skippedAssociations.Clear();
        _edgeTargetsAnsweredAsMissing.Clear();
        _pendingFormulaChanges.Clear();
        _archiveFormulaChanges.Clear();
        _archiveLifecycle = null;
        _lockEnforcer = null;
        _dataPolicyEnforcer = null;
        _callerImport = false;
        _caller = null;
        _blueprintLockSummary = RtImportBlueprintLockSummary.Empty;
    }

    /// <inheritdoc />
    public IReadOnlyList<RtImportGuardEntry> GuardEntries => _guardEntries.ToArray();

    /// <inheritdoc />
    public IReadOnlyList<RtImportArchiveColumnAddition> ArchiveColumnAdditions => _archiveColumnAdditions.ToArray();

    /// <inheritdoc />
    public IReadOnlyList<RtImportSkippedAssociation> SkippedAssociations => _skippedAssociations.ToArray();

    /// <inheritdoc />
    public IReadOnlyList<RtImportComputedFormulaChange> ArchiveFormulaChanges => _archiveFormulaChanges.ToArray();

    /// <inheritdoc />
    public RtImportBlueprintLockSummary BlueprintLockSummary => _lockEnforcer?.Summary ?? _blueprintLockSummary;

    public async Task ImportTextAsync(IRuntimeRepository runtimeRepository, string jsonText,
        ImportStrategy importStrategy, CancellationToken? cancellationToken = null,
        RtImportBlankingPolicy blankingPolicy = RtImportBlankingPolicy.Keep,
        IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings = null)
    {
        ResetImportState();
        _blankingPolicy = blankingPolicy;
        _confirmedBlankings = confirmedBlankings;
        _lockEnforcer = null; // AB#6392: text imports are system flows
        logger.LogInformation("Importing RT entities using text started");

        // AB#8325: disposing the session aborts the transaction when the import fails before the commit.
        using var session = await runtimeRepository.GetSessionAsync().ConfigureAwait(false);
        try
        {
            session.StartTransaction();

            OperationResult operationResult = new();
            var rtModelRoot = await _rtYamlSerializer.DeserializeAsync(jsonText, "-", operationResult)
                .ConfigureAwait(false);
            ValidateCkModels(runtimeRepository.TenantId, rtModelRoot.Dependencies);
            PreflightAttributeAccess(runtimeRepository.TenantId, rtModelRoot.Entities);
            await ImportEntityAsync(session, rtModelRoot.Entities, runtimeRepository, importStrategy)
                .ConfigureAwait(false);

            await session.CommitTransactionAsync().ConfigureAwait(false);
            await ApplyArchiveColumnAdditionsAsync().ConfigureAwait(false);

            logger.LogInformation("{Count} entities, {AssociationsCount} associations imported", _entityImportIds.Count,
                _associationsCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Import of RT model failed");
            throw;
        }
    }

    public async Task ImportModelAsync(IRuntimeRepository runtimeRepository, RtModelRootTcDto rtModelRoot,
        ImportStrategy importStrategy, CancellationToken? cancellationToken = null,
        RtImportBlankingPolicy blankingPolicy = RtImportBlankingPolicy.Keep,
        IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings = null)
    {
        ResetImportState();
        _blankingPolicy = blankingPolicy;
        _confirmedBlankings = confirmedBlankings;
        _lockEnforcer = null; // AB#6392: model imports are system flows
        logger.LogInformation("Importing RT entities using text started");

        if (!cacheService.IsTenantLoaded(runtimeRepository.TenantId))
        {
            await runtimeRepository.LoadCacheForTenantAsync(cacheService).ConfigureAwait(false);
        }

        // AB#8325: disposing the session aborts the transaction when the import fails before the commit.
        using var session = await runtimeRepository.GetSessionAsync().ConfigureAwait(false);
        try
        {
            session.StartTransaction();

            ValidateCkModels(runtimeRepository.TenantId, rtModelRoot.Dependencies);
            PreflightAttributeAccess(runtimeRepository.TenantId, rtModelRoot.Entities);
            await ImportEntityAsync(session, rtModelRoot.Entities, runtimeRepository, importStrategy)
                .ConfigureAwait(false);

            await session.CommitTransactionAsync().ConfigureAwait(false);
            await ApplyArchiveColumnAdditionsAsync().ConfigureAwait(false);

            logger.LogInformation("{Count} entities, {AssociationsCount} associations imported", _entityImportIds.Count,
                _associationsCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Import of RT model failed");
            throw;
        }
    }

    public Task ImportAsync(IRuntimeRepository runtimeRepository, string filePath, string contentType,
        ImportStrategy importStrategy, CancellationToken? cancellationToken = null,
        RtImportBlankingPolicy blankingPolicy = RtImportBlankingPolicy.Keep,
        IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings = null)
    {
        return ImportFileAsync(runtimeRepository, filePath, contentType, importStrategy, null, cancellationToken,
            blankingPolicy, confirmedBlankings);
    }

    public Task ImportAsCallerAsync(IRuntimeRepository runtimeRepository, string filePath, string contentType,
        ImportStrategy importStrategy, RtImportCallerContext caller, CancellationToken? cancellationToken = null,
        RtImportBlankingPolicy blankingPolicy = RtImportBlankingPolicy.Keep,
        IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings = null)
    {
        ArgumentNullException.ThrowIfNull(caller);
        return ImportFileAsync(runtimeRepository, filePath, contentType, importStrategy, caller, cancellationToken,
            blankingPolicy, confirmedBlankings);
    }

    private async Task ImportFileAsync(IRuntimeRepository runtimeRepository, string filePath, string contentType,
        ImportStrategy importStrategy, RtImportCallerContext? caller, CancellationToken? cancellationToken,
        RtImportBlankingPolicy blankingPolicy, IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings)
    {
        ResetImportState();
        _blankingPolicy = blankingPolicy;
        _confirmedBlankings = confirmedBlankings;
        _callerImport = caller != null;
        _caller = caller;
        logger.LogInformation("Importing RT entities using file started");

        if (!cacheService.IsTenantLoaded(runtimeRepository.TenantId))
        {
            await runtimeRepository.LoadCacheForTenantAsync(cacheService).ConfigureAwait(false);
        }

        // AB#8325: disposing the session aborts the transaction when the import fails before the commit.
        using var session = await runtimeRepository.GetSessionAsync().ConfigureAwait(false);
        try
        {
            session.StartTransaction();

            // AB#6392: zero cost unless a user-initiated import meets a tenant with an opted-in policy.
            _lockEnforcer = await ImportBlueprintLockEnforcer.TryCreateAsync(logger, cacheService,
                dataPermissionResolver, auditEventSink, runtimeRepository, caller).ConfigureAwait(false);
            // The caller's data-permission write rules, applied to every bulk before it is written.
            _dataPolicyEnforcer = await ImportDataPolicyEnforcer.TryCreateAsync(logger, cacheService,
                dataPermissionResolver, auditEventSink, runtimeRepository, caller).ConfigureAwait(false);

            await using (var stream = File.OpenRead(filePath))
            {
                if (contentType.ToLower() == ExchangeMimeTypes.MimeTypeYaml)
                {
                    OperationResult operationResult = new();
                    var rtModelRootDto = await _rtYamlSerializer.DeserializeAsync(stream, filePath, operationResult)
                        .ConfigureAwait(false);
                    ValidateCkModels(runtimeRepository.TenantId, rtModelRootDto.Dependencies);
                    PreflightAttributeAccess(runtimeRepository.TenantId, rtModelRootDto.Entities);
                    PreflightIdentityOwnedWrites(runtimeRepository.TenantId, caller, rtModelRootDto.Entities);
                    PreflightTypeWriteAccess(runtimeRepository.TenantId, caller, rtModelRootDto.Entities);
                    await PreflightDefaultWritersAsync(runtimeRepository, caller,
                        TypeWriteAccessGuard.TargetsOf(rtModelRootDto.Entities)).ConfigureAwait(false);
                    await PreflightStoredTypesAsync(session, runtimeRepository, caller,
                        StoredTypeTargetsOf(rtModelRootDto.Entities)).ConfigureAwait(false);
                    await PreflightGenericCreateAsync(session, runtimeRepository, caller,
                        rtModelRootDto.Entities.Select(e => (e.CkTypeId, e.RtId))).ConfigureAwait(false);
                    await PreflightBlueprintLockAsync(session, runtimeRepository, importStrategy,
                        rtModelRootDto.Entities.Select(e => (e.CkTypeId, e.RtId))).ConfigureAwait(false);
                    await ImportEntityAsync(session, rtModelRootDto.Entities, runtimeRepository, importStrategy)
                        .ConfigureAwait(false);
                }
                else
                {
                    // The JSON stream is imported in bulks; the preflights must see the whole file before the first
                    // bulk is written, so the ids are collected in a first pass over the file. The pass is only made
                    // when a preflight needs it: the blueprint lock on an Upsert, the generic-create check on a
                    // tenant that has a type whose method replaces the generic create.
                    var checkGenericCreate = caller != null &&
                                             GenericCreateNewEntityCheck.TenantHasReplacingMethod(cacheService,
                                                 runtimeRepository.TenantId);
                    var checkBlueprintLock = _lockEnforcer != null && importStrategy == ImportStrategy.Upsert;
                    // AB#7767: the attribute-access check needs the values, so it is part of the same first pass; the
                    // pass is skipped on tenants without a Hidden or MethodOnly attribute.
                    var checkAttributeAccess =
                        RtAttributeAccessCheck.TenantHasRestrictedAttribute(cacheService, runtimeRepository.TenantId);
                    // AB#8042: identity associations, caller path only.
                    var checkIdentityOwned = caller != null &&
                                             RtIdentityOwnedWriteCheck.TenantHasIdentityModel(cacheService,
                                                 runtimeRepository.TenantId);
                    // AB#8574: the type write restriction (writeAccess), caller path only.
                    var checkTypeWriteAccess = caller != null &&
                                               TypeWriteAccessGuard.TenantHasRestrictedType(cacheService,
                                                   runtimeRepository.TenantId);
                    // The default writer rule, caller path only; never off, its token-deciding entries are always enforced.
                    var checkDefaultWriters = caller != null &&
                                              !DefaultWriteGuard.IsOff(dataPermissionResolver.DefaultWritePolicy ??
                                                                       RtDefaultWritePolicy.Default);
                    if (checkGenericCreate || checkBlueprintLock || checkAttributeAccess || checkIdentityOwned ||
                        checkTypeWriteAccess || checkDefaultWriters)
                    {
                        var restrictedWrites = new List<RestrictedAttributeWrite>();
                        var identityOwnedWrites = new List<IdentityOwnedWrite>();
                        var typeWriteRefusals = new List<OperationMessage>();
                        var defaultWriteTargets = new Dictionary<(RtCkId<CkTypeId>, bool, string), TypeWriteTarget>();
                        var entityIds = await CollectEntityIdsAsync(filePath, cancellationToken,
                                checkAttributeAccess ? runtimeRepository.TenantId : null, restrictedWrites,
                                checkIdentityOwned ? identityOwnedWrites : null, runtimeRepository.TenantId,
                                checkTypeWriteAccess ? caller : null, typeWriteRefusals,
                                checkDefaultWriters ? defaultWriteTargets : null)
                            .ConfigureAwait(false);
                        ThrowIfAttributeAccessRefused(runtimeRepository.TenantId, restrictedWrites);
                        ThrowIfIdentityOwnedWritesRefused(runtimeRepository.TenantId, caller, identityOwnedWrites);
                        ThrowIfTypeWriteAccessRefused(runtimeRepository.TenantId, caller, typeWriteRefusals);
                        await PreflightDefaultWritersAsync(runtimeRepository, caller, defaultWriteTargets.Values)
                            .ConfigureAwait(false);
                        await PreflightGenericCreateAsync(session, runtimeRepository, caller, entityIds)
                            .ConfigureAwait(false);
                        await PreflightBlueprintLockAsync(session, runtimeRepository, importStrategy, entityIds)
                            .ConfigureAwait(false);
                    }

                    using var rtDeserializeStream = await rtJsonSerializer
                        .DeserializeStreamAsync(stream, cancellationToken).ConfigureAwait(false);
                    ValidateCkModels(runtimeRepository.TenantId, rtDeserializeStream.Dependencies.ToList());
                    // AB#8325: each bulk is written inside the awaited import, in file order, before the next bulk is read.
                    // A failing bulk (e.g. message 141, a seed or archive guard, a duplicate key) fails the import, and the
                    // transaction is committed only after the last bulk was written. (The former async void event handler
                    // let the call return and commit before the writes and lost their exceptions.)
                    await foreach (var bulk in rtDeserializeStream.ReadBulksAsync(cancellationToken ?? CancellationToken.None)
                                       .ConfigureAwait(false))
                    {
                        // AB#10489: judged per bulk, before it is written. The import runs in one transaction, so a
                        // refused bulk leaves nothing of the file written, and the file is read only once.
                        await PreflightStoredTypesAsync(session, runtimeRepository, caller, StoredTypeTargetsOf(bulk))
                            .ConfigureAwait(false);
                        await ImportEntityAsync(session, bulk, runtimeRepository, importStrategy).ConfigureAwait(false);
                    }
                }
            }

            await session.CommitTransactionAsync().ConfigureAwait(false);
            await ApplyArchiveColumnAdditionsAsync().ConfigureAwait(false);

            if (_lockEnforcer != null)
            {
                await _lockEnforcer.ReportAsync().ConfigureAwait(false);
                _blueprintLockSummary = _lockEnforcer.Summary;
            }

            logger.LogInformation("{Count} entities, {AssociationsCount} associations imported", _entityImportIds.Count,
                _associationsCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Import of RT model failed");
            throw;
        }
    }

    /// <summary>
    /// AB#6392: preflight of a user-initiated import over the whole file (see
    /// <see cref="ImportBlueprintLockEnforcer.PreflightAsync"/>). An Insert cannot overwrite an existing entity
    /// (the database refuses a duplicate id), so only Upsert needs the stored state.
    /// </summary>
    private async Task PreflightBlueprintLockAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        ImportStrategy importStrategy, IEnumerable<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)> entityIds)
    {
        if (_lockEnforcer == null || importStrategy != ImportStrategy.Upsert)
        {
            return;
        }

        await _lockEnforcer.PreflightAsync(session, entityIds, runtimeRepository).ConfigureAwait(false);
    }

    /// <summary>
    /// Preflight of a user-initiated import (caller path only): a NEW entity of a type whose static method declares
    /// <c>replacesGenericCreate</c> (own or inherited) cannot be created by an import, exactly as the GraphQL generic
    /// create refuses it; only the method may create it. An entity whose rtId is already stored is updated as before
    /// (also with Upsert). The check runs for Insert and Upsert, before the first write, and fails the whole file
    /// with one <see cref="ExchangeException"/> that lists every offender. The system path (no caller: blueprint
    /// seed data, <c>ImportModelAsync</c>) is not checked here; the blueprint writers run the same check
    /// (<see cref="GenericCreateNewEntityCheck"/>) before they call the import.
    /// </summary>
    private async Task PreflightGenericCreateAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        RtImportCallerContext? caller, IEnumerable<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)> entityIds)
    {
        if (caller == null)
        {
            return;
        }

        var offenders = await GenericCreateNewEntityCheck
            .FindAsync(cacheService, runtimeRepository, session, entityIds).ConfigureAwait(false);
        if (offenders.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} new entity(ies) of types whose method replaces the generic create (client '{ClientId}')",
            runtimeRepository.TenantId, offenders.Count, RtLoggableCaller.ClientName(caller.ClientId));
        throw ExchangeException.GenericCreateReplacedByMethod(offenders.Select(o =>
            MessageCodes.ImportRtCreateReplacedByMethod($"{o.CkTypeId.SemanticVersionedFullName}@{o.RtId}", o.RtId,
                o.CkTypeId.SemanticVersionedFullName, o.Method.QualifiedMethodId,
                GenericCreateReplacement.ReasonToken)).ToList());
    }

    /// <summary>
    /// AB#7767: an import (every path, user-initiated or system, so also the blueprint seed) cannot set an attribute
    /// that only a CK method may write (<c>access: Hidden</c> or <c>MethodOnly</c>; ReadOnly stays importable).
    /// Runs over the whole entity list before the first write and fails the whole file with one
    /// <see cref="ExchangeException"/> that lists every offender.
    /// </summary>
    private void PreflightAttributeAccess(string tenantId, IReadOnlyCollection<RtEntityTcDto> entities)
    {
        if (!RtAttributeAccessCheck.TenantHasRestrictedAttribute(cacheService, tenantId))
        {
            return;
        }

        ThrowIfAttributeAccessRefused(tenantId, RtAttributeAccessCheck.Find(cacheService, tenantId, entities));
    }

    /// <summary>
    /// AB#8042: a user-initiated import (caller path only) cannot set an identity association
    /// (<see cref="IdentityOwnedWrites" />): only the identity service writes them, through its REST API and methods. Runs over
    /// the whole entity list before the first write and fails the whole file with one <see cref="ExchangeException"/>
    /// (message 140) that lists every offender. The system path (no caller: blueprint seed, <c>ImportModelAsync</c>,
    /// <c>ImportTextAsync</c>) is not checked.
    /// </summary>
    private void PreflightIdentityOwnedWrites(string tenantId, RtImportCallerContext? caller,
        IReadOnlyCollection<RtEntityTcDto> entities)
    {
        if (caller == null || !RtIdentityOwnedWriteCheck.TenantHasIdentityModel(cacheService, tenantId))
        {
            return;
        }

        ThrowIfIdentityOwnedWritesRefused(tenantId, caller, RtIdentityOwnedWriteCheck.Find(cacheService, tenantId, entities));
    }

    /// <summary>
    /// AB#10489: what an import writes by rtId - each entity (insert or upsert; judged as exactly its named type) and the
    /// target of each of its association edges (judged with its subtree; the origin is the entity itself). An entity or
    /// edge target without a CK type is kept with a <c>null</c> type: <see cref="PreflightStoredTypesAsync" /> refuses it
    /// on the caller path (fail closed).
    /// </summary>
    private static (IReadOnlyList<DataPermissionWriteGuard.NotVisibleChange> Entities,
        IReadOnlyList<DataPermissionWriteGuard.NotVisibleChange> AssociationTargets) StoredTypeTargetsOf(
            IEnumerable<RtEntityTcDto> entities)
    {
        var entityTargets = new List<DataPermissionWriteGuard.NotVisibleChange>();
        var associationTargets = new List<DataPermissionWriteGuard.NotVisibleChange>();
        foreach (var entity in entities)
        {
            entityTargets.Add(new DataPermissionWriteGuard.NotVisibleChange(entity.CkTypeId, entity.RtId,
                RtDataAction.Write));
            foreach (var association in entity.Associations ?? [])
            {
                associationTargets.Add(new DataPermissionWriteGuard.NotVisibleChange(association.TargetCkTypeId,
                    association.TargetRtId, RtDataAction.Write));
            }
        }

        return (entityTargets, associationTargets);
    }

    /// <summary>
    /// AB#10489: a user-initiated import (caller path only) cannot replace an entity, or attach an association edge to
    /// one, whose rtId is stored as a type outside the named type's subtree (a sibling type sharing the collection, a
    /// record without a stored type, or a named type the CK cache does not know): the import writes by id, so naming
    /// an unguarded sibling would otherwise overwrite a guarded entity past <c>writeAccess</c> and the default writer
    /// rule. Runs over the whole YAML file before the first write, and over each bulk of a JSON file before that bulk is
    /// written (the import is one transaction); an entity fails the import answered like a missing entity, an edge target
    /// stored as another type is answered like a missing edge target (AB#10499, option A: the dangling-edge filter drops
    /// the edge with the same audit event and skipped list). A named type the CK cache does not know fails the import
    /// (fail closed, whether or not the rtId exists). An entity or edge target
    /// without a CK type cannot be judged and fails the import with its own message (fail closed). Every refusal is
    /// counted (<see cref="StoredTypeWriteRefusals" />). The system path (no caller: blueprint seed,
    /// <c>ImportModelAsync</c>, <c>ImportTextAsync</c>) is not checked.
    /// </summary>
    private async Task PreflightStoredTypesAsync(IOctoSession session, IRuntimeRepository runtimeRepository,
        RtImportCallerContext? caller,
        (IReadOnlyList<DataPermissionWriteGuard.NotVisibleChange> Entities,
            IReadOnlyList<DataPermissionWriteGuard.NotVisibleChange> AssociationTargets) targets)
    {
        if (caller == null)
        {
            return;
        }

        // The declared type is not nullable, but a deserialized entity or edge can carry none (fail closed).
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        var untyped = targets.Entities.Concat(targets.AssociationTargets).FirstOrDefault(t => t.CkTypeId == null);
        if (untyped != null)
        {
            logger.LogWarning(
                "Import into '{TenantId}' rejected: an entity or association target of the file names no CK type (client '{ClientId}')",
                runtimeRepository.TenantId, RtLoggableCaller.ClientName(caller.ClientId));
            throw StoredTypeTargets.ThrowUntypedTarget(untyped.RtId, StoredTypeWriteRefusals.Paths.RtImport);
        }

        // A YAML file is read in one piece, so its ids are read in chunks, as the data-policy check does.
        StoredTypeTargets.StoredRecordReader read = async (_, addressedTypeId, rtIds) =>
        {
            var records = new List<RtEntity>();
            foreach (var chunk in rtIds.Chunk(ImportDataPolicyEnforcer.StoredReadChunkSize))
            {
                records.AddRange(await runtimeRepository.GetRawRtEntitiesByRtIdAsync(session, addressedTypeId, chunk)
                    .ConfigureAwait(false));
            }

            return StoredTypeTargets.ByRtId(records);
        };
        var refusal = await StoredTypeTargets.FindFirstStoredAsAnotherTypeAsync(runtimeRepository.TenantId,
            cacheService, targets.Entities, read, exactType: true).ConfigureAwait(false);
        if (refusal == null)
        {
            // AB#10499 (decided by Odin, option A): an edge target stored as another type is answered exactly like a
            // missing target - the dangling-edge filter drops the edge with the same audit event and skipped list, and
            // nothing is written to the stored record. A named type the CK cache does not know still fails the import
            // (it is refused whether or not the target exists, so it tells nothing).
            foreach (var edgeRefusal in await StoredTypeTargets.FindStoredAsAnotherTypeAsync(
                         runtimeRepository.TenantId, cacheService, targets.AssociationTargets, read)
                         .ConfigureAwait(false))
            {
                if (edgeRefusal.Reason == StoredTypeWriteRefusals.Reasons.UnknownType)
                {
                    refusal = edgeRefusal;
                    break;
                }

                StoredTypeWriteRefusals.Count(StoredTypeWriteRefusals.Paths.RtImport, edgeRefusal.Reason);
                _edgeTargetsAnsweredAsMissing.Add((edgeRefusal.Target.CkTypeId, edgeRefusal.Target.RtId));
            }

            if (refusal == null)
            {
                return;
            }
        }

        StoredTypeWriteRefusals.Count(StoredTypeWriteRefusals.Paths.RtImport, refusal.Reason);

        logger.LogWarning(
            "Import into '{TenantId}' rejected: an rtId of the file is stored as a type outside the named type (client '{ClientId}')",
            runtimeRepository.TenantId, RtLoggableCaller.ClientName(caller.ClientId));
        throw RuntimeRepositoryException.EntityNotFound(refusal.Target.CkTypeId, refusal.Target.RtId);
    }

    /// <summary>
    /// AB#8574: a user-initiated import (caller path only) cannot write entities, or association edges at either end, of a
    /// type whose <c>writeAccess</c> block does not admit the initiating caller (<see cref="RtImportCallerContext.PrincipalKind" />,
    /// <see cref="RtImportCallerContext.WriteChannel" />; an unknown principal kind is refused). Runs over the whole entity list
    /// before the first write and fails the whole file with one <see cref="ExchangeException"/> (message 144) that lists every
    /// offender. The system path (no caller: blueprint seed, <c>ImportModelAsync</c>, <c>ImportTextAsync</c>) is not checked.
    /// </summary>
    private void PreflightTypeWriteAccess(string tenantId, RtImportCallerContext? caller,
        IReadOnlyCollection<RtEntityTcDto> entities)
    {
        if (caller == null || !TypeWriteAccessGuard.TenantHasRestrictedType(cacheService, tenantId))
        {
            return;
        }

        ThrowIfTypeWriteAccessRefused(tenantId, caller, TypeWriteAccessGuard.Find(cacheService, tenantId,
            caller.PrincipalKind, caller.WriteChannel, TypeWriteAccessGuard.TargetsOf(entities)));
    }

    /// <summary>
    /// The default writer rule (<see cref="RtDefaultWritePolicy" />) for a user-initiated import (caller path only): every
    /// entity, and both ends of every association edge, of a type that no enforced data policy and no <c>writeAccess</c>
    /// governs needs a role of the type's writer set among the caller's roles (<see cref="RtImportCallerContext.Roles" />;
    /// unknown roles count as none, fail closed). Enforce fails the whole file before the first write with one
    /// <see cref="ExchangeException"/> (message 178); AuditOnly publishes one audit event per type and imports. The system
    /// path (no caller: blueprint seed, <c>ImportModelAsync</c>, <c>ImportTextAsync</c>) is not checked.
    /// </summary>
    private async Task PreflightDefaultWritersAsync(IRuntimeRepository runtimeRepository,
        RtImportCallerContext? caller, IEnumerable<TypeWriteTarget> targets)
    {
        var policy = dataPermissionResolver.DefaultWritePolicy ?? RtDefaultWritePolicy.Default;
        if (caller == null || DefaultWriteGuard.IsOff(policy))
        {
            return;
        }

        var tenantId = runtimeRepository.TenantId;
        var securityContext = RtSecurityContext.ForUser(caller.SubjectId, caller.Roles ?? [], caller.PrincipalKind)
            .WithClientId(caller.ClientId);
        if (!string.IsNullOrWhiteSpace(caller.WriteChannel))
        {
            securityContext = securityContext.WithWriteChannel(caller.WriteChannel);
        }

        var policyTable = await dataPermissionResolver.GetPolicyTableAsync(runtimeRepository).ConfigureAwait(false);
        var violations = DefaultWriteGuard.Find(cacheService, tenantId, securityContext, policyTable, policy, targets);
        if (violations.Count == 0)
        {
            return;
        }

        DefaultWriteGuard.CountDecisions(violations, caller.PrincipalKind, DefaultWriteGuard.PathRtImport);
        // The lines name the client id the producer passed (RtImportCallerContext.ClientId; none without one),
        // never the subject, which may be a user's sub.
        DefaultWriteGuard.LogDecisions(violations, tenantId, securityContext.ClientId, caller.PrincipalKind,
            securityContext.Roles, caller.WriteChannel, DefaultWriteGuard.PathRtImport, logger);
        var enforced = violations.Where(v => v.Mode == RtDefaultWriteMode.Enforce).ToList();
        if (enforced.Count > 0)
        {
            logger.LogWarning(
                "Import into '{TenantId}' rejected: {Count} write(s) of types the caller holds no writer role for (principal {PrincipalKind}, roles passed: {RolesKnown})",
                tenantId, enforced.Count, caller.PrincipalKind, caller.Roles != null);
            throw ExchangeException.DefaultWriteDenied(enforced
                .Select(v => DefaultWriteGuard.ToMessage(v, securityContext.PrincipalKind, securityContext.Roles))
                .ToList());
        }

        await DefaultWriteGuard.PublishAuditAsync(violations, tenantId, caller.SubjectId, caller.PrincipalKind,
            securityContext.Roles, caller.WriteChannel, DefaultWriteGuard.PathRtImport, auditEventSink, caller.ClientId)
            .ConfigureAwait(false);
    }

    private void ThrowIfTypeWriteAccessRefused(string tenantId, RtImportCallerContext? caller,
        IReadOnlyList<OperationMessage> refusals)
    {
        if (refusals.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} write(s) of types whose writeAccess does not admit the caller (client '{ClientId}', principal {PrincipalKind}, channel {WriteChannel})",
            tenantId, refusals.Count, RtLoggableCaller.ClientName(caller?.ClientId), caller?.PrincipalKind,
            RtLoggableCaller.Name(caller?.WriteChannel));
        throw ExchangeException.TypeWriteAccessDenied(refusals);
    }

    private void ThrowIfIdentityOwnedWritesRefused(string tenantId, RtImportCallerContext? caller,
        IReadOnlyList<IdentityOwnedWrite> offenders)
    {
        if (offenders.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} identity association edge(s), which only the identity service writes (client '{ClientId}')",
            tenantId, offenders.Count, RtLoggableCaller.ClientName(caller?.ClientId));
        throw ExchangeException.IdentityOwnedWriteRestricted(
            offenders.Select(RtIdentityOwnedWriteCheck.ToMessage).ToList());
    }

    private void ThrowIfAttributeAccessRefused(string tenantId, IReadOnlyList<RestrictedAttributeWrite> offenders)
    {
        if (offenders.Count == 0)
        {
            return;
        }

        logger.LogWarning(
            "Import into '{TenantId}' rejected: {Count} value(s) for attributes that only a CK method may write (access Hidden or MethodOnly)",
            tenantId, offenders.Count);
        throw ExchangeException.AttributeWriteRestricted(
            offenders.Select(RtAttributeAccessCheck.ToMessage).ToList());
    }

    private async Task<List<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)>> CollectEntityIdsAsync(string filePath,
        CancellationToken? cancellationToken, string? accessCheckTenantId = null,
        List<RestrictedAttributeWrite>? restrictedWrites = null, List<IdentityOwnedWrite>? identityOwnedWrites = null,
        string? tenantId = null, RtImportCallerContext? typeWriteAccessCaller = null,
        List<OperationMessage>? typeWriteRefusals = null,
        Dictionary<(RtCkId<CkTypeId>, bool, string), TypeWriteTarget>? defaultWriteTargets = null)
    {
        var ids = new List<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)>();
        await using var stream = File.OpenRead(filePath);
        using var rtDeserializeStream = await rtJsonSerializer.DeserializeStreamAsync(stream, cancellationToken)
            .ConfigureAwait(false);
        await foreach (var bulk in rtDeserializeStream.ReadBulksAsync(cancellationToken ?? CancellationToken.None)
                           .ConfigureAwait(false))
        {
            ids.AddRange(bulk.Select(e => (e.CkTypeId, e.RtId)));
            if (accessCheckTenantId != null && restrictedWrites != null)
            {
                restrictedWrites.AddRange(RtAttributeAccessCheck.Find(cacheService, accessCheckTenantId, bulk));
            }

            if (identityOwnedWrites != null && tenantId != null)
            {
                identityOwnedWrites.AddRange(RtIdentityOwnedWriteCheck.Find(cacheService, tenantId, bulk));
            }

            if (typeWriteAccessCaller != null && typeWriteRefusals != null && tenantId != null)
            {
                typeWriteRefusals.AddRange(TypeWriteAccessGuard.Find(cacheService, tenantId,
                    typeWriteAccessCaller.PrincipalKind, typeWriteAccessCaller.WriteChannel,
                    TypeWriteAccessGuard.TargetsOf(bulk)));
            }

            if (defaultWriteTargets != null)
            {
                // One target per type, exactness and operation is enough: the rule judges the type only.
                foreach (var target in TypeWriteAccessGuard.TargetsOf(bulk))
                {
                    defaultWriteTargets.TryAdd((target.CkTypeId, target.ExactType, target.Operation), target);
                }
            }
        }

        return ids;
    }

    private void ValidateCkModels(string tenantId, ICollection<CkModelIdVersionRange> ckModelIdRanges)
    {
        var unsatisfiedRanges = cacheService.EnsureModelIdRanges(tenantId, ckModelIdRanges);
        if (unsatisfiedRanges.Any())
        {
            throw ExchangeException.CkModelsMissing(tenantId, unsatisfiedRanges);
        }
    }

    private async Task ImportEntityAsync(IOctoSession session, IEnumerable<RtEntityTcDto> modelRtEntities,
        IRuntimeRepository runtimeRepository, ImportStrategy importStrategy)
    {
        // Materialize once so the runtime-state preserve pass and the import loop below both
        // operate on the same DTO instances (the preserve pass rewrites seed attribute values
        // in place) and a lazy/single-pass IEnumerable can't be enumerated twice.
        var entities = modelRtEntities as IReadOnlyList<RtEntityTcDto> ?? modelRtEntities.ToList();

        // AB#6392: a user-initiated import never sets the blueprint bookkeeping attributes of opted-in types
        // (an export of another tenant carries them). Synchronous, before the first await.
        _lockEnforcer?.StripBlueprintAttributes(entities,
            value => ToTransportValue(cacheService, runtimeRepository.TenantId, value));

        // On Upsert the DB layer runs a full ReplaceOne, which would overwrite every attribute
        // on the existing document — including CK attributes flagged isRuntimeState that
        // services/operators own at runtime (deployment/communication status, sync counters,
        // stream-data Archive.Status, …). Preserve those from the existing entity before the
        // import so no Upsert caller (blueprint apply, plain RT ImportRt, CK-model migration)
        // can silently trample them. Insert can't overwrite (it errors on an existing id), so
        // there is nothing to preserve there.
        if (importStrategy == ImportStrategy.Upsert)
        {
            await PreserveRuntimeStateAttributesAsync(session, entities, runtimeRepository).ConfigureAwait(false);
        }

        await Parallel.ForEachAsync(entities, async (modelRtEntity, token) =>
        {
            var ckTypeGraph = cacheService.GetRtCkType(runtimeRepository.TenantId, modelRtEntity.CkTypeId);

            var rtEntity = await runtimeRepository.CreateTransientRtEntityByRtCkIdAsync(modelRtEntity.CkTypeId)
                .ConfigureAwait(false);
            rtEntity.RtId = modelRtEntity.RtId;
            rtEntity.RtChangedDateTime = modelRtEntity.RtChangedDateTime ?? DateTime.UtcNow;
            // AB#8684: an Upsert of an existing entity keeps its creation stamp unless the model carries one (an export
            // does, a seed does not).
            _existingCreation.TryGetValue((modelRtEntity.CkTypeId, modelRtEntity.RtId), out var existingCreation);
            rtEntity.RtCreationDateTime = modelRtEntity.RtCreationDateTime ?? existingCreation.CreatedAt ?? DateTime.UtcNow;
            rtEntity.RtWellKnownName = modelRtEntity.RtWellKnownName;
            rtEntity.RtCreatedBy = modelRtEntity.RtCreatedBy ?? existingCreation.CreatedBy;
            rtEntity.RtState = modelRtEntity.RtState;

            // Atomic check-and-insert across Parallel.ForEachAsync workers; HashSet is not
            // thread-safe and a separate Contains + Add racily hits its internal resize.
            // AB#6652: the set is per import (see ResetImportState), so a hit is a real duplicate inside this
            // payload: an input-data problem, not a service error. Upsert stores one of the entries (the bulk
            // write replaces in queue order, which the parallel loop does not fix), Insert fails on the
            // second one with a duplicate key.
            if (!_entityImportIds.TryAdd(rtEntity.RtId, 0))
            {
                // The tenant is named here; the blueprint id comes from the log scope of the blueprint apply.
                logger.LogWarning(
                    "Duplicate RtId '{RtEntityRtId}' within one import payload of tenant '{TenantId}'; with Upsert only " +
                    "one of the entries is stored, with Insert the duplicate is rejected by the database",
                    rtEntity.RtId, runtimeRepository.TenantId);
            }

            token.ThrowIfCancellationRequested();
            AssignAttributes(runtimeRepository, modelRtEntity, ckTypeGraph, rtEntity, "type", ckTypeGraph.CkTypeId);

            // AB#4772: the bulk import path bypasses the entity rule engine, so an entity missing
            // a mandatory attribute would be stored in a state its CK type forbids (AB#4771:
            // seeded rollups without Archive.Columns broke the non-null GraphQL field for the
            // whole archives list). Collect violations here; they are reported (and, in strict
            // mode, rejected) before anything is written.
            // AB#7450: records and RecordArray items are inspected too (API-path parity); a nested
            // violation carries its path, e.g. "System.Communication-1/ExternalId at States[3]".
            var missingMandatory = FindMissingMandatoryMembers(ckTypeGraph.AllAttributes.Values, rtEntity,
                ResolveRecordFunc(runtimeRepository.TenantId));
            if (missingMandatory.Count > 0)
            {
                _mandatoryViolations.Enqueue((rtEntity.RtId, modelRtEntity.CkTypeId, missingMandatory));
            }

            _importEntityQueue.Enqueue(rtEntity);

            if (modelRtEntity.Associations is { Count: > 0 })
            {
                foreach (var association in modelRtEntity.Associations)
                {
                    var ckAssociationRoleGraph =
                        cacheService.GetRtCkAssociationRole(runtimeRepository.TenantId, association.RoleId);

                    var rtAssociation = new RtAssociation
                    {
                        AssociationRoleId = association.RoleId,
                        RtState = rtEntity.RtState, // We take over the state of the entity.
                        OriginRtId = rtEntity.RtId,
                        OriginCkTypeId = rtEntity.CkTypeId!,
                        TargetRtId = association.TargetRtId,
                        TargetCkTypeId = association.TargetCkTypeId,
                        TargetCkAttributeIds = association.TargetCkAttributeIds
                    };

                    AssignAttributes(runtimeRepository, association, ckAssociationRoleGraph, rtAssociation,
                        "association", ckAssociationRoleGraph.CkRoleId);

                    _importAssociationQueue.Enqueue(rtAssociation);
                    Interlocked.Increment(ref _associationsCount);
                }
            }
        }).ConfigureAwait(false);
        logger.LogInformation("{EntityCount} entities (total imports of {Count}) imported", _importEntityQueue.Count,
            _entityImportIds.Count);
        await ReportMandatoryViolationsAsync(runtimeRepository.TenantId).ConfigureAwait(false);
        if (_dataPolicyEnforcer != null)
        {
            // The caller's data-permission write rules, on the entities and association edges as they will be written
            // (after the preserve pass and attribute assignment), before anything of the bulk is written or replaced.
            await _dataPolicyEnforcer.CheckAsync(session, runtimeRepository, _importEntityQueue.ToArray(),
                _importAssociationQueue.ToArray()).ConfigureAwait(false);
        }

        await ImportToDatabase(session, runtimeRepository, importStrategy).ConfigureAwait(false);
    }

    /// <summary>
    /// The exact predicate the entity rule engine applies on API inserts (see
    /// <c>EntityRuleEngine.SetDefaultValuesOnInsert</c>): an attribute is a violation when it is
    /// not optional, carries no value on the entity, and neither default values nor an
    /// auto-increment reference exist to ever fill it. Attributes WITH defaults/auto-increment
    /// are deliberately not flagged — that keeps parity with what an API insert would accept,
    /// even though the import path applies neither (stage-2 scope decision on AB#4772).
    /// Exposed as the testable seam of the validation.
    /// </summary>
    internal static List<CkTypeAttributeGraph> FindMissingMandatoryAttributes(
        IEnumerable<CkTypeAttributeGraph> attributeGraphs, RtTypeWithAttributes rtType)
    {
        List<CkTypeAttributeGraph>? missing = null;
        foreach (var attribute in attributeGraphs)
        {
            if (attribute.IsOptional)
            {
                continue;
            }

            if (rtType.Attributes.TryGetValue(attribute.AttributeName, out var value) && value != null &&
                // AB#5532: "" in a Secret slot is stored as "not set".
                !(attribute.ValueType == AttributeValueTypesDto.Secret && SecretWriteNormalizer.IsNotSetValue(value)))
            {
                continue;
            }

            if (attribute.DefaultValues != null || !string.IsNullOrWhiteSpace(attribute.AutoIncrementReference))
            {
                continue;
            }

            (missing ??= []).Add(attribute);
        }

        return missing ?? [];
    }

    /// <summary>
    /// AB#7450: <see cref="FindMissingMandatoryAttributes"/> plus the same check inside every
    /// <c>Record</c> value and every item of a <c>RecordArray</c> value (nested records included),
    /// exactly like <c>EntityRuleEngine.SetDefaultValuesOnInsert</c> recurses on the API path.
    /// A record-valued attribute that is absent or null is not inspected. Returns one entry per
    /// violation: the CK attribute id for a top-level attribute, and
    /// <c>"&lt;ckAttributeId&gt; at &lt;path&gt;"</c> for a record member, with the path built from
    /// attribute names (<c>States[3]</c>, <c>Config.Items[0]</c>). Records whose CK record cannot be
    /// resolved are skipped (the import already fails for them while assigning attributes).
    /// </summary>
    internal static List<string> FindMissingMandatoryMembers(
        IEnumerable<CkTypeAttributeGraph> attributeGraphs, RtTypeWithAttributes rtType,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord)
    {
        var attributes = attributeGraphs as IReadOnlyCollection<CkTypeAttributeGraph> ?? attributeGraphs.ToList();
        var result = FindMissingMandatoryAttributes(attributes, rtType)
            .Select(a => a.CkAttributeId.ToString()).ToList();
        CollectMissingInRecords(attributes, rtType, resolveRecord, null, result);
        return result;
    }

    private static void CollectMissingInRecords(IEnumerable<CkTypeAttributeGraph> attributeGraphs,
        RtTypeWithAttributes rtType, Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, string? parentPath,
        List<string> result)
    {
        foreach (var attribute in attributeGraphs)
        {
            if (attribute.ValueType is not (AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray) ||
                !rtType.Attributes.TryGetValue(attribute.AttributeName, out var value) || value == null)
            {
                continue;
            }

            var path = parentPath == null ? attribute.AttributeName : $"{parentPath}.{attribute.AttributeName}";
            if (attribute.ValueType == AttributeValueTypesDto.Record)
            {
                InspectRecord(value as RtRecord, path, resolveRecord, result);
                continue;
            }

            if (value is not IEnumerable items || value is string)
            {
                continue;
            }

            var index = 0;
            foreach (var item in items)
            {
                InspectRecord(item as RtRecord, $"{path}[{index}]", resolveRecord, result);
                index++;
            }
        }
    }

    private static void InspectRecord(RtRecord? record, string path,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, List<string> result)
    {
        if (record == null)
        {
            return;
        }

        var recordGraph = resolveRecord(record.CkRecordId);
        if (recordGraph == null)
        {
            return;
        }

        var members = recordGraph.AllAttributes.Values.ToList();
        result.AddRange(FindMissingMandatoryAttributes(members, record)
            .Select(a => $"{a.CkAttributeId} at {path}"));
        CollectMissingInRecords(members, record, resolveRecord, path, result);
    }

    /// <summary>
    /// Stage-2 rollout of the AB#4772 hardening: logs every collected mandatory-attribute
    /// violation as a warning and publishes one audit event per entity (tenant event log via the
    /// host's <c>IAuditEventSink</c>). When <see cref="RtImportOptions.StrictMandatoryValidation"/>
    /// is on, throws BEFORE anything is written so the import fails atomically. An audit-trail
    /// failure never blocks the import in non-strict mode.
    /// </summary>
    private async Task ReportMandatoryViolationsAsync(string tenantId)
    {
        if (_mandatoryViolations.IsEmpty)
        {
            return;
        }

        var violations = _mandatoryViolations.ToArray();
        foreach (var (rtId, ckTypeId, missing) in violations)
        {
            logger.LogWarning(
                "Imported entity '{CkTypeId}@{RtId}' is missing mandatory attribute(s) {MissingAttributes} " +
                "(no default value or auto-increment reference). The stored entity violates its CK type; " +
                "non-null GraphQL fields on these attributes will fail (AB#4772).",
                ckTypeId, rtId, string.Join(", ", missing));

            try
            {
                await rtImportAuditTrail.RecordMissingMandatoryAttributesAsync(tenantId, ckTypeId, rtId, missing)
                    .ConfigureAwait(false);
            }
            catch (Exception e)
            {
                logger.LogWarning(e,
                    "Failed to publish the missing-mandatory-attributes audit event for '{CkTypeId}@{RtId}'",
                    ckTypeId, rtId);
            }
        }

        if (importOptions.StrictMandatoryValidation)
        {
            var summary = string.Join("; ", violations
                .Take(20)
                .Select(v => $"{v.CkTypeId}@{v.RtId}: {string.Join(", ", v.MissingCkAttributeIds)}"));
            if (violations.Length > 20)
            {
                summary += $"; … {violations.Length - 20} more";
            }

            throw ExchangeException.MandatoryAttributesMissing(violations.Length, summary);
        }
    }

    private static bool HasStructuredElementForStringArrayAttribute(CkTypeAttributeGraph typeAttributeGraph,
        object? value)
    {
        if (typeAttributeGraph.ValueType != AttributeValueTypesDto.StringArray)
        {
            return false;
        }

        if (value is JsonElement { ValueKind: JsonValueKind.Array } jsonArray)
        {
            return jsonArray.EnumerateArray()
                .Any(jsonElement => StructuredAttributeValueRule.IsStructuredValue(jsonElement));
        }

        if (value is string or JValue || value is not IEnumerable elements)
        {
            return false;
        }

        return elements.Cast<object?>().Any(StructuredAttributeValueRule.IsStructuredValue);
    }

    private static readonly JsonSerializerOptions MigrationRecordJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private IEnumerable? RecordArrayElements(object? value, RtCkId<CkAttributeId> attributeId)
    {
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
            JsonElement { ValueKind: JsonValueKind.Array } jsonArray => jsonArray.EnumerateArray()
                .Select(jsonElement => RecordFromJsonElement(jsonElement, attributeId)).ToList(),
            JsonElement jsonElement => new[] { jsonElement },
            IEnumerable elements => elements,
            _ => null
        };
    }

    private static bool HasNoRecordId(RtRecordTcDto record)
    {
        return record.CkRecordId is null;
    }

    private static bool IsUnreadableRecordValue(object? recordValue)
    {
        return recordValue switch
        {
            null => false,
            RtRecordTcDto record => HasNoRecordId(record),
            _ => true
        };
    }

    private static bool IsNonListValueForRecordArray(object? value)
    {
        return value is string || value is not (null or JsonElement or IEnumerable);
    }

    private object RecordFromJsonElement(JsonElement jsonElement, RtCkId<CkAttributeId> attributeId)
    {
        if (jsonElement.ValueKind != JsonValueKind.Object)
        {
            return jsonElement;
        }

        try
        {
            return jsonElement.Deserialize<RtRecordTcDto>(MigrationRecordJsonOptions) ?? (object)jsonElement;
        }
        catch (Exception readException) when (readException is JsonException or ModelParseException)
        {
            logger.LogError(readException, "A JSON value of attribute '{AttributeId}' is not a readable record",
                attributeId);
            return jsonElement;
        }
    }

    private void AssignAttributes<TKey>(IRuntimeRepository runtimeRepository,
        RtTypeWithAttributesTcDto rtTypeWithAttributesDto,
        CkTypeWithAttributesGraph ckTypeWithAttributesGraph, RtTypeWithAttributes rtTypeWithAttributes,
        string elementType, CkId<TKey> ckId)
        where TKey : IComparable<TKey>, ICkElementId
    {
        foreach (var modelAttribute in rtTypeWithAttributesDto.Attributes)
        {
            var typeAttributeGraph =
                ckTypeWithAttributesGraph.AllAttributes.Values.FirstOrDefault(a =>
                    a.CkAttributeId.Equals(modelAttribute.Id));
            if (typeAttributeGraph == null)
            {
                logger.LogError("'{ModelAttributeId}' does not exit on type '{CkTypeId}'", modelAttribute.Id,
                    ckId);
                throw ExchangeException.AttributeNotFound(modelAttribute.Id, elementType, ckId);
            }

            if (StructuredAttributeValueRule.IsStructuredValueForStringAttribute(typeAttributeGraph, modelAttribute.Value))
            {
                logger.LogError("'{ModelAttributeId}' is a String attribute of '{CkId}' but holds a list or record",
                    modelAttribute.Id, ckId);
                throw ExchangeException.StructuredValueForStringAttribute(typeAttributeGraph.AttributeName, elementType,
                    ckId);
            }

            if (HasStructuredElementForStringArrayAttribute(typeAttributeGraph, modelAttribute.Value))
            {
                logger.LogError(
                    "'{ModelAttributeId}' is a StringArray attribute of '{CkId}' but an element is a list or record",
                    modelAttribute.Id, ckId);
                throw ExchangeException.StructuredElementForStringArrayAttribute(typeAttributeGraph.AttributeName,
                    elementType, ckId);
            }

            if (typeAttributeGraph.ValueType == AttributeValueTypesDto.Record)
            {
                var recordValue = modelAttribute.Value is JsonElement { ValueKind: JsonValueKind.Object } recordJson
                    ? RecordFromJsonElement(recordJson, modelAttribute.Id)
                    : modelAttribute.Value;
                if (IsUnreadableRecordValue(recordValue))
                {
                    logger.LogError("'{ModelAttributeId}' is a Record attribute of '{CkId}' but the value is not a record",
                        modelAttribute.Id, ckId);
                    throw ExchangeException.NonRecordValueForRecordAttribute(typeAttributeGraph.AttributeName,
                        elementType, ckId);
                }

                if (recordValue is RtRecordTcDto rtRecordDto)
                {
                    var ckRecordGraph = cacheService.GetRtCkRecord(runtimeRepository.TenantId, rtRecordDto.CkRecordId);

                    var rtRecord = new RtRecord { CkRecordId = ckRecordGraph.CkRecordId.ToRtCkId() };
                    AssignAttributes(runtimeRepository, rtRecordDto, ckRecordGraph, rtRecord, elementType, ckId);

                    rtTypeWithAttributes.SetAttributeValue(typeAttributeGraph.AttributeName,
                        typeAttributeGraph.ValueType, rtRecord);
                }

                continue;
            }

            if (typeAttributeGraph.ValueType == AttributeValueTypesDto.RecordArray)
            {
                if (IsNonListValueForRecordArray(modelAttribute.Value))
                {
                    logger.LogError(
                        "'{ModelAttributeId}' is a RecordArray attribute of '{CkId}' but the value is not a list",
                        modelAttribute.Id, ckId);
                    throw ExchangeException.NonRecordElementForRecordArrayAttribute(
                        typeAttributeGraph.AttributeName, elementType, ckId);
                }

                var rtRecords = new List<RtRecord>();
                if (RecordArrayElements(modelAttribute.Value, modelAttribute.Id) is { } rtRecordDtoList)
                {
                    foreach (var element in rtRecordDtoList)
                    {
                        if (element is not RtRecordTcDto record || HasNoRecordId(record))
                        {
                            logger.LogError(
                                "'{ModelAttributeId}' is a RecordArray attribute of '{CkId}' but an element is not a record",
                                modelAttribute.Id, ckId);
                            throw ExchangeException.NonRecordElementForRecordArrayAttribute(
                                typeAttributeGraph.AttributeName, elementType, ckId);
                        }

                        var ckRecordGraph = cacheService.GetRtCkRecord(runtimeRepository.TenantId, record.CkRecordId);

                        var rtRecord = new RtRecord { CkRecordId = ckRecordGraph.CkRecordId.ToRtCkId() };
                        AssignAttributes(runtimeRepository, record, ckRecordGraph, rtRecord, elementType, ckId);

                        rtRecords.Add(rtRecord);
                    }
                }

                rtTypeWithAttributes.SetAttributeValue(typeAttributeGraph.AttributeName, typeAttributeGraph.ValueType,
                    rtRecords);
                continue;
            }

            if (typeAttributeGraph.ValueType == AttributeValueTypesDto.Enum)
            {
                if (typeAttributeGraph.ValueCkEnumId == null)
                {
                    logger.LogError(
                        "'{ModelAttributeId}' defines unknown enum '{CkEnumId}' at type '{CkTypeId}'",
                        modelAttribute.Id,
                        typeAttributeGraph.ValueCkEnumId, ckId);
                    throw ExchangeException.CkEnumIdNotDefined(typeAttributeGraph);
                }

                var ckEnumGraph = cacheService.GetCkEnum(runtimeRepository.TenantId, typeAttributeGraph.ValueCkEnumId);

                if (modelAttribute.Value == null)
                {
                    rtTypeWithAttributes.SetAttributeValue(typeAttributeGraph.AttributeName,
                        typeAttributeGraph.ValueType,
                        null);
                    continue;
                }

                var value = ckEnumGraph.Values.FirstOrDefault(x => x.Key.Equals(modelAttribute.Value) ||
                                                                   x.Key.ToString().Equals(modelAttribute.Value) ||
                                                                   String.Compare(x.Name,
                                                                       modelAttribute.Value?.ToString(),
                                                                       StringComparison.OrdinalIgnoreCase) == 0);
                if (value == null)
                {
                    logger.LogError(
                        "'{ModelAttributeId}' defines unknown enum value '{EnumValue}' at type '{CkTypeId}'",
                        modelAttribute.Id,
                        modelAttribute.Value, ckId);
                    throw ExchangeException.CkEnumWithOutOfRange(typeAttributeGraph, modelAttribute.Value);
                }

                rtTypeWithAttributes.SetAttributeValue(typeAttributeGraph.AttributeName, typeAttributeGraph.ValueType,
                    value.Key);
                continue;
            }

            rtTypeWithAttributes.SetAttributeValue(typeAttributeGraph.AttributeName, typeAttributeGraph.ValueType,
                modelAttribute.Value);
        }
    }

    private async Task ImportToDatabase(IOctoSession session, IRuntimeRepository runtimeRepository,
        ImportStrategy importStrategy)
    {
        logger.LogInformation("Importing {Count} to database", _importEntityQueue.Count);

        try
        {
            var importEntities = new List<RtEntity>();
            var importAssociations = new List<RtAssociation>();

            var entityMax = _importEntityQueue.Count;
            var associationsMax = _importAssociationQueue.Count;

            for (var i = 0; i < entityMax; i++)
            {
                if (_importEntityQueue.TryDequeue(out var tmp))
                {
                    importEntities.Add(tmp);
                }
                else
                {
                    break;
                }
            }

            for (var i = 0; i < associationsMax; i++)
            {
                if (_importAssociationQueue.TryDequeue(out var tmp))
                {
                    importAssociations.Add(tmp);
                }
                else
                {
                    break;
                }
            }

            var bulkInsertStrategy = importStrategy == ImportStrategy.Insert
                ? BulkInsertStrategies.InsertOnly
                : BulkInsertStrategies.Upsert;

            if (importEntities.Any())
            {
                logger.LogInformation("Adding entities...");
                await runtimeRepository.BulkInsertRtEntitiesAsync(session, importEntities,
                    new BulkOperationOptions { InsertStrategy = bulkInsertStrategy }).ConfigureAwait(false);
            }

            if (importAssociations.Any())
            {
                // The bulk write below has no endpoint check — an edge whose origin or target
                // resolves nowhere would be stored as a dead row. Drop such dangling edges (and
                // warn) before writing (AB#5005). A complete archive carries both ends, so
                // restore/blueprint imports skip nothing here.
                importAssociations = await FilterDanglingAssociationsAsync(session, runtimeRepository,
                    importEntities, importAssociations).ConfigureAwait(false);
            }

            if (importAssociations.Any() && importStrategy == ImportStrategy.Upsert)
            {
                // The bulk write upserts an edge on (role, origin, target) and never checks the
                // role's cardinality, so a to-one role pointed at a different target than the
                // tenant holds would gain a second edge (AB#5296). Replace instead of append.
                importAssociations = await ReplaceToOneAssociationsAsync(session, runtimeRepository,
                    importAssociations).ConfigureAwait(false);
            }

            if (importAssociations.Any())
            {
                logger.LogInformation("Adding associations...");
                await runtimeRepository.BulkRtAssociationsAsync(session, importAssociations,
                    new BulkOperationOptions { InsertStrategy = bulkInsertStrategy }).ConfigureAwait(false);
            }


            logger.LogInformation("Add to database completed");
        }
        catch (Exception e) when (e is not (ReleasedDocumentLockedException or StornoRefusedException
                                       or DocumentAuditEntryAppendOnlyException or ExchangeException))
        {
            // A refusal of the released-document lock reaches the caller as it is: the same error as on every API.
            throw ExchangeException.BulkImportError(e);
        }
    }

    /// <summary>
    /// Drops association edges whose origin or target resolves to no entity — neither one carried
    /// by this import nor already present in the target tenant (AB#5005). The bulk association
    /// write has no endpoint check, so a dangling edge would be persisted as a dead row that no
    /// query can resolve (e.g. a permission imported without the role that grants it). Kept edges
    /// are returned; skipped ones are counted and surfaced through <see cref="IRtImportAuditTrail"/>
    /// (tenant event log) plus a warning log. A complete archive carries both ends of every edge,
    /// so restore/blueprint imports drop nothing.
    /// </summary>
    private async Task<List<RtAssociation>> FilterDanglingAssociationsAsync(IOctoSession session,
        IRuntimeRepository runtimeRepository, List<RtEntity> importEntities,
        List<RtAssociation> importAssociations)
    {
        // Valid endpoints = everything the archive brought in ...
        var validIds = new HashSet<OctoObjectId>(importEntities.Select(e => e.RtId));

        // ... plus referenced endpoints that already exist in the tenant. Group the
        // referenced-but-not-imported ids by CK type for one batch existence query per type.
        var referencedByType = new Dictionary<RtCkId<CkTypeId>, HashSet<OctoObjectId>>();
        void CollectReference(RtCkId<CkTypeId>? ckTypeId, OctoObjectId rtId)
        {
            if (ckTypeId == null || validIds.Contains(rtId))
            {
                return;
            }

            if (!referencedByType.TryGetValue(ckTypeId, out var set))
            {
                set = [];
                referencedByType[ckTypeId] = set;
            }

            set.Add(rtId);
        }

        foreach (var association in importAssociations)
        {
            CollectReference(association.OriginCkTypeId, association.OriginRtId);
            CollectReference(association.TargetCkTypeId, association.TargetRtId);
        }

        foreach (var referenced in referencedByType)
        {
            var existing = await runtimeRepository
                .GetRtEntitiesByIdAsync(session, referenced.Key, referenced.Value.ToList(),
                    RtEntityQueryOptions.Create())
                .ConfigureAwait(false);
            foreach (var entity in existing.Items)
            {
                validIds.Add(entity.RtId);
            }
        }

        // AB#10499: an edge target the caller preflight found stored as another type does not exist under the named
        // type, whatever the typed read or the entities of the file say: the edge is dropped like a dangling one.
        var (kept, skippedCount, samples) = PartitionDanglingAssociations(validIds, importAssociations,
            answeredAsMissing: _edgeTargetsAnsweredAsMissing);
        if (skippedCount == 0)
        {
            return kept;
        }

        _skippedAssociations.AddRange(ToSkippedAssociations(importAssociations, kept));

        logger.LogWarning(
            "Skipped {SkippedCount} association edge(s) on import into '{TenantId}' because an endpoint " +
            "entity exists neither in the archive nor in the tenant. Sample: {Sample}",
            skippedCount, runtimeRepository.TenantId, string.Join("; ", samples));

        try
        {
            await rtImportAuditTrail
                .RecordSkippedDanglingEdgesAsync(runtimeRepository.TenantId, skippedCount, samples)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to publish the skipped-dangling-edges audit event");
        }

        return kept;
    }

    /// <summary>
    /// On an Upsert import, makes an imported edge of a to-one outbound association role
    /// (multiplicity One / ZeroOrOne on the origin type) REPLACE the edge the origin currently
    /// carries on that role, instead of being appended next to it (AB#5296). The bulk association
    /// write upserts on (role, origin, target) without any cardinality check, so a seed or archive
    /// that points a to-one role at a different target than the tenant holds used to leave two
    /// edges on a role that allows one — the state the GraphQL path's cardinality guard
    /// (<c>GraphRuleEngine</c>, AB#1922) forbids and the UI cannot untangle (the FinAPI adapter on
    /// prod-1 carried both the seeded meshmakers-dev and the hand-set meshmakers-public
    /// HelmRepository edge). Stale edges are deleted in the same session before the write; an edge
    /// whose target already matches is left to the upsert. A duplicate to-one edge inside the import
    /// itself keeps its first declaration. Replacements are surfaced through
    /// <see cref="IRtImportAuditTrail"/> plus a warning log. Insert imports are untouched: they
    /// target empty tenants and cannot overwrite an existing entity anyway.
    /// </summary>
    private async Task<List<RtAssociation>> ReplaceToOneAssociationsAsync(IOctoSession session,
        IRuntimeRepository runtimeRepository, List<RtAssociation> importAssociations)
    {
        var toOneByRole = new Dictionary<(RtCkId<CkTypeId> OriginCkTypeId, RtCkId<CkAssociationRoleId> RoleId), bool>();

        bool IsToOne(RtAssociation association)
        {
            if (association.AssociationRoleId == null)
            {
                return false;
            }

            var key = (OriginCkTypeId: association.OriginCkTypeId, RoleId: association.AssociationRoleId);
            if (!toOneByRole.TryGetValue(key, out var isToOne))
            {
                isToOne = IsToOneOutboundRole(runtimeRepository.TenantId, key.OriginCkTypeId, key.RoleId);
                toOneByRole[key] = isToOne;
            }

            return isToOne;
        }

        var toOneImports = importAssociations.Where(IsToOne).ToList();
        if (toOneImports.Count == 0)
        {
            return importAssociations;
        }

        // The query options carry a single role id, so read the tenant's current edges one role
        // at a time, for exactly the origins the import touches on that role.
        var existingEdges = new List<RtAssociation>();
        foreach (var roleGroup in toOneImports.GroupBy(a => a.AssociationRoleId!))
        {
            var origins = roleGroup
                .Select(a => new RtEntityId(a.OriginCkTypeId, a.OriginRtId))
                .Distinct()
                .ToList();
            var resultSet = await runtimeRepository.GetRtAssociationsAsync(session, origins,
                    RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, roleGroup.Key))
                .ConfigureAwait(false);
            existingEdges.AddRange(resultSet.Values.SelectMany(r => r.Items));
        }

        var (kept, stale, samples) = PartitionToOneAssociations(importAssociations, IsToOne, existingEdges);
        var droppedDuplicates = importAssociations.Count - kept.Count;
        if (droppedDuplicates > 0)
        {
            logger.LogWarning(
                "Dropped {DroppedCount} imported edge(s) into '{TenantId}' that declare a second target for a " +
                "to-one association role already declared by the same import; the first declaration wins",
                droppedDuplicates, runtimeRepository.TenantId);
        }

        if (stale.Count == 0)
        {
            return kept;
        }

        logger.LogWarning(
            "Replacing {ReplacedCount} existing to-one association edge(s) in '{TenantId}' because the import " +
            "points the role at a different target. Sample: {Sample}",
            stale.Count, runtimeRepository.TenantId, string.Join("; ", samples));

        var unlinkedTargets = stale
            .Where(edge => DefaultWriteGuard.IsTokenDeciding(cacheService, runtimeRepository.TenantId,
                edge.TargetCkTypeId))
            .Select(edge => new TypeWriteTarget(edge.TargetCkTypeId, edge.TargetRtId,
                TypeWriteAccessGuard.OperationAssociation));
        await PreflightDefaultWritersAsync(runtimeRepository, _caller, unlinkedTargets).ConfigureAwait(false);

        await runtimeRepository.DeleteRtAssociationsByIdAsync(session, stale.Select(e => e.AssociationId))
            .ConfigureAwait(false);

        try
        {
            await rtImportAuditTrail
                .RecordReplacedToOneEdgesAsync(runtimeRepository.TenantId, stale.Count, samples)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Failed to publish the replaced-to-one-edges audit event");
        }

        return kept;
    }

    private bool IsToOneOutboundRole(string tenantId, RtCkId<CkTypeId> originCkTypeId,
        RtCkId<CkAssociationRoleId> roleId)
    {
        if (!cacheService.TryGetRtCkType(tenantId, originCkTypeId, out var ckTypeGraph) || ckTypeGraph == null)
        {
            // Unknown origin type: the import fails downstream anyway; nothing to replace here.
            return false;
        }

        var associationGraph = ckTypeGraph.Associations.Out.All
            .FirstOrDefault(a => a.CkRoleId.ToRtCkId() == roleId);
        return associationGraph is { Multiplicity: MultiplicitiesDto.One or MultiplicitiesDto.ZeroOrOne };
    }

    /// <summary>
    /// Pure partition for the to-one replacement (AB#5296): returns the imported edges to write
    /// (a second imported target for the same origin + to-one role is dropped, first declaration
    /// wins), the existing tenant edges that must be deleted because the import points the same
    /// origin + role at a different target, and a bounded human-readable sample of those
    /// replacements. <paramref name="isToOne"/> tells which imported edges belong to a to-one role;
    /// <paramref name="existingEdges"/> are the tenant's current outbound edges on those roles for
    /// the imported origins. Exposed as the testable seam of the replacement step.
    /// </summary>
    internal static (List<RtAssociation> Kept, List<RtAssociation> StaleExisting, List<string> ReplacedSamples)
        PartitionToOneAssociations(IReadOnlyList<RtAssociation> importAssociations,
            Func<RtAssociation, bool> isToOne, IReadOnlyList<RtAssociation> existingEdges, int sampleCap = 10)
    {
        var kept = new List<RtAssociation>(importAssociations.Count);
        var importedTargetByOriginRole =
            new Dictionary<(OctoObjectId Origin, RtCkId<CkAssociationRoleId> Role), RtAssociation>();

        foreach (var association in importAssociations)
        {
            if (!isToOne(association) || association.AssociationRoleId == null)
            {
                kept.Add(association);
                continue;
            }

            var key = (association.OriginRtId, association.AssociationRoleId);
            if (importedTargetByOriginRole.TryAdd(key, association))
            {
                kept.Add(association);
            }
        }

        var stale = new List<RtAssociation>();
        var samples = new List<string>();
        foreach (var existing in existingEdges)
        {
            if (existing.AssociationRoleId == null ||
                !importedTargetByOriginRole.TryGetValue((existing.OriginRtId, existing.AssociationRoleId),
                    out var imported) ||
                existing.TargetRtId == imported.TargetRtId)
            {
                continue;
            }

            stale.Add(existing);
            if (samples.Count < sampleCap)
            {
                samples.Add(
                    $"{existing.AssociationRoleId} {existing.OriginCkTypeId}@{existing.OriginRtId}: " +
                    $"{existing.TargetCkTypeId}@{existing.TargetRtId} -> {imported.TargetCkTypeId}@{imported.TargetRtId}");
            }
        }

        return (kept, stale, samples);
    }

    /// <summary>
    /// AB#9651: the edges of <paramref name="importAssociations" /> that are not in <paramref name="kept" /> (same
    /// instances), in import order, as the contract type callers read from <see cref="SkippedAssociations" />.
    /// </summary>
    internal static IEnumerable<RtImportSkippedAssociation> ToSkippedAssociations(
        IReadOnlyList<RtAssociation> importAssociations, IReadOnlyList<RtAssociation> kept)
    {
        var keptSet = new HashSet<RtAssociation>(kept, ReferenceEqualityComparer.Instance);
        return importAssociations
            .Where(a => !keptSet.Contains(a) && a.AssociationRoleId != null)
            .Select(a => new RtImportSkippedAssociation(a.AssociationRoleId!, a.OriginCkTypeId, a.OriginRtId,
                a.TargetCkTypeId, a.TargetRtId,
                a.Attributes.Count > 0 || a.TargetCkAttributeIds is { Count: > 0 }));
    }

    /// <summary>
    /// Pure partition of import associations into kept (both endpoints in
    /// <paramref name="validEndpointIds"/>) and skipped (dangling), with a bounded human-readable
    /// sample of the skipped edges. Exposed as the testable seam of the AB#5005 filter. A target named in
    /// <paramref name="answeredAsMissing"/> (stored as another type, AB#10499) counts as missing.
    /// </summary>
    internal static (List<RtAssociation> Kept, int SkippedCount, List<string> SkippedSamples)
        PartitionDanglingAssociations(ISet<OctoObjectId> validEndpointIds,
            IReadOnlyList<RtAssociation> importAssociations, int sampleCap = 10,
            IReadOnlySet<(RtCkId<CkTypeId> CkTypeId, OctoObjectId RtId)>? answeredAsMissing = null)
    {
        var kept = new List<RtAssociation>(importAssociations.Count);
        var samples = new List<string>();
        var skippedCount = 0;

        foreach (var association in importAssociations)
        {
            var originOk = validEndpointIds.Contains(association.OriginRtId);
            var targetOk = validEndpointIds.Contains(association.TargetRtId) &&
                           answeredAsMissing?.Contains((association.TargetCkTypeId, association.TargetRtId)) != true;
            if (originOk && targetOk)
            {
                kept.Add(association);
                continue;
            }

            skippedCount++;
            if (samples.Count >= sampleCap)
            {
                continue;
            }

            var missing = !originOk && !targetOk
                ? "both endpoints"
                : !originOk
                    ? $"origin {association.OriginCkTypeId}@{association.OriginRtId}"
                    : $"target {association.TargetCkTypeId}@{association.TargetRtId}";
            samples.Add(
                $"{association.AssociationRoleId} {association.OriginCkTypeId}@{association.OriginRtId} -> " +
                $"{association.TargetCkTypeId}@{association.TargetRtId} (missing {missing})");
        }

        return (kept, skippedCount, samples);
    }

    /// <summary>
    /// For every entity in the import model that already exists in the tenant repo, replaces the
    /// incoming values for CK-attributes the TENANT owns with the existing value — i.e. every
    /// attribute whose effective <see cref="AttributeOwnershipDto"/> is not
    /// <see cref="AttributeOwnershipDto.SeedOwned"/> (AB#5187): <c>TenantOwned</c>,
    /// <c>RuntimeState</c> and <c>Secret</c>. Attributes declared with the deprecated
    /// <c>isRuntimeState: true</c> alias resolve to <c>RuntimeState</c> and behave exactly as
    /// before. Runs only for <see cref="ImportStrategy.Upsert"/> (an Insert cannot overwrite an
    /// existing entity). Fresh tenants and brand-new entities are silent no-ops.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Why this exists: an Upsert import maps to a full <c>ReplaceOne</c> in the MongoDB layer —
    /// every attribute on the existing document is overwritten by the import's values, even for
    /// attributes that carry runtime state services/operators own (deployment/communication status,
    /// last-error fields, sync sequence numbers, stream-data <c>Archive.Status</c>). Without this,
    /// re-importing a seed/YAML that carries those attributes resets them to whatever default the
    /// import file holds — e.g. a "Deployed" adapter flipping back to "Undeployed" on a blueprint
    /// version bump, or an activated stream-data archive silently reverting to Disabled on a
    /// blueprint re-apply or a plain <c>ImportRt -r</c> (AB#4582 / AB#4589).
    /// </para>
    /// <para>
    /// This lives at the single import choke point so every Upsert caller — blueprint seed apply,
    /// the plain <c>ImportRt</c> CLI path, and CK-model migration entity writes — gets the guarantee
    /// automatically. Preservation carries every existing preserved value into the incoming model:
    /// values the model declares are overwritten in place, and values the model OMITS are injected
    /// (AB#5232 — the full ReplaceOne would otherwise clear them; omission is the normal seed shape
    /// for engine-owned bookkeeping like the rollup watermark). Additive attributes (new in this CK
    /// bump) fall through to the imported value on a pre-existing entity, and entities that don't
    /// exist yet are untouched.
    /// </para>
    /// <para>
    /// AB#6313: the same pass also guards the attributes the blueprint owns (SeedOwned). A seed value
    /// that is empty or omitted - or a JSON text that empties a string the tenant filled - never
    /// replaces a non-empty tenant value (see <see cref="SeedValueGuard"/> for the rule); such cases
    /// are logged and listed in <see cref="GuardEntries"/>. This is what would have protected the EDA
    /// adapter configuration blanked by an EdaIntegration update (AB#6310).
    /// </para>
    /// <para>
    /// AB#8684: the pass also records the creation stamp (<c>RtCreationDateTime</c>, <c>RtCreatedBy</c>) of every stored
    /// entity, so the replace keeps it, and it never falls back to the imported values: when the CK type cannot be
    /// resolved (after one cache reload) or the stored entities cannot be read, the import is stopped before anything
    /// is written.
    /// </para>
    /// <para>
    /// A stored entity that is archived is written over and made active too. It keeps its stored values like any other,
    /// except the runtime state, see <see cref="TakesRuntimeStateOfImport" />.
    /// </para>
    /// </remarks>
    private async Task PreserveRuntimeStateAttributesAsync(IOctoSession session,
        IReadOnlyList<RtEntityTcDto> modelRtEntities, IRuntimeRepository runtimeRepository)
    {
        // Group by CkTypeId so we can batch one repo query per type instead of per entity.
        // Entities with an empty rtId can't be looked up — they are always treated as new.
        var entitiesByType = modelRtEntities
            .Where(e => !e.RtId.Equals(OctoObjectId.Empty))
            .GroupBy(e => e.CkTypeId)
            .ToList();

        if (entitiesByType.Count == 0)
        {
            return;
        }

        var totalPreserved = 0;

        foreach (var typeGroup in entitiesByType)
        {
            // Look up the CK type to find which attributes are flagged. AB#8684: a type that cannot be resolved here is
            // never skipped (skipping let the seed values replace the stored runtime state). The tenant's cache may be
            // in the middle of a reload or stale after a tenant update (a CK change invalidates it while a blueprint
            // applies its seed), so it is reloaded once; a type the tenant still does not know stops the import - before
            // anything is written.
            if (!cacheService.TryGetRtCkType(runtimeRepository.TenantId, typeGroup.Key, out var ckTypeGraph) ||
                ckTypeGraph == null)
            {
                await runtimeRepository.LoadCacheForTenantAsync(cacheService).ConfigureAwait(false);

                if (!cacheService.TryGetRtCkType(runtimeRepository.TenantId, typeGroup.Key, out ckTypeGraph) ||
                    ckTypeGraph == null)
                {
                    var entityCount = typeGroup.Count();
                    logger.LogError(
                        "Import stopped before any write: CK type '{CkTypeId}' of {EntityCount} imported entity(ies) " +
                        "is unknown in tenant '{TenantId}' even after reloading the CK cache; the stored runtime state " +
                        "(e.g. DeploymentState) cannot be preserved",
                        typeGroup.Key, entityCount, runtimeRepository.TenantId);
                    throw ExchangeException.CkTypeNotResolvableForUpsert(runtimeRepository.TenantId,
                        typeGroup.Key.ToString(), entityCount);
                }
            }

            // Materialize the preserved-attribute set once per type.
            var flaggedAttributes = SelectPreservedAttributes(ckTypeGraph!);

            // AB#5532: seed-owned record attributes whose records hold Secret members. The seed record
            // replaces the stored one, but a seed only carries empty values for secrets (decision 9) -
            // the stored secret of the element with the same record key is kept.
            var resolveRecord = ResolveRecordFunc(runtimeRepository.TenantId);
            // AB#8141: on the caller path the same pass also carries the stored values of record members that only a CK
            // method may write (access MethodOnly or Hidden), so an upsert that omits such a member does not lose it.
            // A record attribute that is itself MethodOnly or Hidden is carried over whole (see below), not walked.
            // A record value may hold a record derived from the declared one (AB#8141 reopen), so on the caller path a
            // protected member of any derived record selects the attribute too.
            var derivedRecords = _callerImport ? DerivedRecordsFunc(runtimeRepository.TenantId) : null;
            var secretRecordAttributes = ckTypeGraph!.AllAttributes.Values
                .Where(a => !a.Ownership.IsPreservedOnUpsert() &&
                            (!_callerImport || a.IsWritableOutsideMethod) &&
                            a.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray &&
                            a.ValueCkRecordId != null &&
                            RecordHasSecretMembers(resolveRecord(a.ValueCkRecordId.ToRtCkId()), resolveRecord, [],
                                includeMethodOnlyMembers: _callerImport, derivedRecords))
                .ToList();

            // Runtime state attributes with secrets inside: over an archived entity the import writes its own records (see
            // TakesRuntimeStateOfImport), but a stored secret is kept there like in a seed-owned record.
            var runtimeStateRecordsWithSecrets = flaggedAttributes
                .Where(a => a.Ownership == AttributeOwnershipDto.RuntimeState &&
                            a.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray &&
                            a.ValueCkRecordId != null &&
                            RecordHasSecretMembers(resolveRecord(a.ValueCkRecordId.ToRtCkId()), resolveRecord, []))
                .ToList();

            // AB#6313: the seed-owned attributes are guarded against blanking, so a type needs the
            // existing-entity lookup unless it has no attributes at all.
            var seedOwnedAttributes = SelectGuardedAttributes(ckTypeGraph);

            // AB#8059 / AB#8053: a user-initiated import must not change an attribute that only a CK method may write
            // (access MethodOnly or Hidden) - not by a value (refused by the access preflight, message 139) and not by
            // omission: the Upsert is a full replace, and under the blanking policy Allow (or a confirmation) an omitted
            // SeedOwned value would be cleared, e.g. a lockout reset on System.Identity/User. On the caller path these
            // attributes are therefore preserved like runtime state, whatever the policy. The system path is unchanged.
            if (_callerImport)
            {
                var methodOnly = seedOwnedAttributes.Where(a => !a.IsWritableOutsideMethod).ToList();
                flaggedAttributes.AddRange(methodOnly);
                seedOwnedAttributes = seedOwnedAttributes.Except(methodOnly).ToList();
            }

            // AB#8684: no fast path for a type without attributes any more - the stored entities are read for every
            // type, because the creation stamp of an existing entity is kept as well (see _existingCreation).
            var modelEntities = typeGroup.ToList();
            var rtIds = modelEntities.Select(e => e.RtId).ToList();

            IReadOnlyDictionary<OctoObjectId, RtEntity> existingByRtId;
            if (_lockEnforcer != null && _lockEnforcer.TryGetStoredEntities(typeGroup.Key, out var sharedStored))
            {
                // AB#6392: the blueprint-lock preflight already read the stored entities of this type for the
                // whole file - reuse them instead of reading again.
                existingByRtId = sharedStored;
            }
            else
            {
                IResultSet<RtEntity> existingEntities;
                try
                {
                    // Archived entities included: the upsert writes over an archived entity as well (and makes it active),
                    // so it must keep its tenant-owned values, secret record members and creation stamp like any other
                    // stored entity. Its runtime state comes from the import (TakesRuntimeStateOfImport).
                    existingEntities = await runtimeRepository.GetRtEntitiesByIdAsync(
                        session, typeGroup.Key, rtIds, RtEntityQueryOptions.Create().Global(includeArchived: true))
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // AB#8684: proceeding with the imported values would replace the runtime state (a deployed
                    // pipeline's DeploymentState), the tenant-owned values and the creation stamp of every stored
                    // entity of the type with the seed's. Stop the import instead; the transaction writes nothing.
                    logger.LogError(ex,
                        "Failed to look up existing entities of type {CkTypeId} for runtime-state preservation; the import is stopped",
                        typeGroup.Key);
                    throw ExchangeException.StoredStateNotReadable(runtimeRepository.TenantId, typeGroup.Key.ToString(), ex);
                }

                existingByRtId = existingEntities.Items.ToDictionary(e => e.RtId);
            }

            foreach (var modelEntity in modelEntities)
            {
                if (!existingByRtId.TryGetValue(modelEntity.RtId, out var existing))
                {
                    // New entity — let the imported value land as-is.
                    continue;
                }

                _existingCreation[(typeGroup.Key, modelEntity.RtId)] = (existing.RtCreationDateTime, existing.RtCreatedBy);

                var isArchived = existing.RtState == RtState.Archived;
                var preservedForEntity = PreserveAttributesForEntity(modelEntity, existing,
                    isArchived
                        ? flaggedAttributes.Where(a => !TakesRuntimeStateOfImport(a, existing)).ToList()
                        : flaggedAttributes,
                    value => ToTransportValue(cacheService, runtimeRepository.TenantId, value));
                if (isArchived)
                {
                    preservedForEntity += PreserveSecretRecordMembers(modelEntity, existing,
                        runtimeStateRecordsWithSecrets, resolveRecord);
                }

                preservedForEntity += PreserveSecretRecordMembers(modelEntity, existing, secretRecordAttributes,
                    resolveRecord,
                    _callerImport ? value => ToTransportValue(cacheService, runtimeRepository.TenantId, value) : null);
                var guardEntries = GuardSeedOwnedAttributesForEntity(modelEntity, existing, seedOwnedAttributes,
                    value => ToTransportValue(cacheService, runtimeRepository.TenantId, value), _blankingPolicy,
                    _confirmedBlankings);
                foreach (var entry in guardEntries)
                {
                    _guardEntries.Enqueue(entry);
                    logger.LogWarning(
                        "Seed {Reason} for attribute {AttributeName} of entity {RtId} (type {CkTypeId}): existing value {Outcome} (policy {Policy})",
                        entry.Reason, entry.AttributeName, entry.RtId, entry.CkTypeId,
                        entry.Applied ? "replaced" : "kept", _blankingPolicy);
                }

                // AB#7872: the import replaces the whole entity, and the table of an activated archive does not
                // follow a changed definition. Refused before anything is written, for every Upsert caller. After
                // the steps above: compared is what this import would store.
                if (ArchiveDefinitionGuard.IsArchive(cacheService, runtimeRepository.TenantId, typeGroup.Key, out _))
                {
                    ArchiveDefinitionGuard.EnsureUnchanged(cacheService, runtimeRepository.TenantId, ckTypeGraph, existing, modelEntity);

                    // AB#7997: a column the seed adds is not written with the definition; the archive lifecycle adds it
                    // with its storage after the commit (ApplyArchiveColumnAdditionsAsync).
                    foreach (var column in ArchiveDefinitionGuard.TakeColumnAdditions(
                                 cacheService, runtimeRepository.TenantId, ckTypeGraph, existing, modelEntity))
                    {
                        _pendingArchiveColumns.Enqueue((existing.RtId, existing.RtWellKnownName, column));
                    }

                    // AB#8255: the seed carries no runtime state of a column; keep the stored one (version pointer,
                    // computed state, a formula change in progress), and turn a changed formula into a versioned change.
                    // Not for a deleted archive: its runtime state describes the table the delete dropped.
                    if (!isArchived)
                    {
                        foreach (var change in ArchiveDefinitionGuard.KeepColumnRuntimeState(
                                     cacheService, runtimeRepository.TenantId, ckTypeGraph, existing, modelEntity))
                        {
                            _pendingFormulaChanges.Enqueue((existing.RtId, existing.RtWellKnownName, change));
                        }
                    }

                    // AB#8332: columns are identified by key, not by position. Keep the stored order, so a seed that lists
                    // the same columns in another order (the lifecycle appends added columns) writes no change.
                    ArchiveDefinitionGuard.KeepColumnOrder(cacheService, runtimeRepository.TenantId, ckTypeGraph, existing, modelEntity);
                }

                if (preservedForEntity > 0)
                {
                    totalPreserved += preservedForEntity;
                    logger.LogDebug(
                        "Preserved {PreservedCount} runtime-state attribute(s) on existing entity {RtId} (type {CkTypeId}) during RT import",
                        preservedForEntity, modelEntity.RtId, typeGroup.Key);
                }
            }
        }

        if (totalPreserved > 0)
        {
            logger.LogInformation(
                "RT import preserved {TotalPreserved} runtime-state attribute value(s) for tenant {TenantId}",
                totalPreserved, runtimeRepository.TenantId);
        }

        await EnsureArchiveLifecycleAsync(runtimeRepository.TenantId).ConfigureAwait(false);
    }

    /// <summary>
    /// AB#7997: before anything is written, makes sure the columns the seed adds to activated archives can be added
    /// after the commit. Without an archive lifecycle (no stream-data backend registered, or stream data off for the
    /// tenant) the import is refused rather than writing column definitions without storage.
    /// </summary>
    private async Task EnsureArchiveLifecycleAsync(string tenantId)
    {
        if ((_pendingArchiveColumns.IsEmpty && _pendingFormulaChanges.IsEmpty) || _archiveLifecycle != null)
        {
            return;
        }

        if (archiveLifecycleServiceProvider != null)
        {
            _archiveLifecycle = await archiveLifecycleServiceProvider.GetAsync(tenantId).ConfigureAwait(false);
        }

        if (_archiveLifecycle == null && _pendingArchiveColumns.TryPeek(out var first))
        {
            throw new ArchiveSchemaImmutableException(first.ArchiveRtId, first.ArchiveName, CkArchiveStatus.Activated,
                "Columns", $"column '{first.Column.Key}' cannot be added because stream data is not available to add its storage");
        }

        if (_archiveLifecycle == null && _pendingFormulaChanges.TryPeek(out var change))
        {
            throw new ArchiveSchemaImmutableException(change.ArchiveRtId, change.ArchiveName, CkArchiveStatus.Activated,
                "Columns", $"the formula of computed column '{change.Change.Name}' cannot be changed because stream data is not available to backfill it");
        }
    }

    /// <summary>
    /// AB#7997: adds the columns the seed declared for activated archives, after the import committed: ingested columns
    /// first (a computed column may reference one), each through the archive lifecycle - <c>ALTER TABLE … ADD COLUMN</c>
    /// for an ingested column, the queued computed-column add (Pending, storage, background backfill, Active) for a
    /// computed one. Every addition is tried and recorded in <see cref="ArchiveColumnAdditions" />; when one failed,
    /// <see cref="ArchiveColumnAdditionFailedException" /> is thrown. The definitions do not name a failed column, so
    /// running the import again retries it.
    /// </summary>
    private async Task ApplyArchiveColumnAdditionsAsync()
    {
        if ((_pendingArchiveColumns.IsEmpty && _pendingFormulaChanges.IsEmpty) || _archiveLifecycle == null)
        {
            return;
        }

        var pending = _pendingArchiveColumns.ToArray();
        _pendingArchiveColumns.Clear();

        foreach (var (archiveRtId, archiveName, column) in pending.OrderBy(p => p.Column.IsComputed ? 1 : 0))
        {
            var label = column.IsComputed ? column.Name ?? column.Key : column.Path ?? column.Key;
            try
            {
                OctoObjectId? jobRtId = null;
                if (column.IsComputed)
                {
                    if (string.IsNullOrWhiteSpace(column.Name) || column.ResultType is not { } resultType)
                    {
                        throw new InvalidOperationException("a computed column needs a Name and a ResultType.");
                    }

                    var job = await _archiveLifecycle.EnqueueAddComputedColumnAsync(
                        archiveRtId, column.Name, column.Formula!, resultType, column.Indexed).ConfigureAwait(false);
                    jobRtId = job?.RtId;
                }
                else
                {
                    await _archiveLifecycle.AddArchiveColumnAsync(archiveRtId, column.Path ?? string.Empty, column.Indexed)
                        .ConfigureAwait(false);
                }

                _archiveColumnAdditions.Add(new RtImportArchiveColumnAddition(
                    archiveRtId, archiveName, label, column.IsComputed, jobRtId, null));
                logger.LogInformation(
                    "Import added {Kind} column '{Column}' to activated archive {ArchiveRtId}",
                    column.IsComputed ? "computed" : "ingested", label, archiveRtId);
            }
            catch (Exception ex)
            {
                _archiveColumnAdditions.Add(new RtImportArchiveColumnAddition(
                    archiveRtId, archiveName, label, column.IsComputed, null, ex.Message));
                logger.LogError(ex, "Import could not add column '{Column}' to activated archive {ArchiveRtId}",
                    label, archiveRtId);
            }
        }

        // AB#8255: after the additions, so a changed formula may reference a column the same seed added.
        await ApplyArchiveFormulaChangesAsync().ConfigureAwait(false);

        if (_archiveColumnAdditions.Any(a => !a.Succeeded))
        {
            throw new ArchiveColumnAdditionFailedException(_archiveColumnAdditions.ToArray());
        }

        if (_archiveFormulaChanges.Any(c => !c.Succeeded))
        {
            throw new ArchiveFormulaChangeFailedException(_archiveFormulaChanges.ToArray());
        }
    }

    /// <summary>
    /// AB#8255: queues the formula changes the seed declared for computed columns of activated archives, after the import
    /// committed (with the live formula in the definition), through <see cref="IArchiveLifecycleService.EnqueueUpdateComputedColumnFormulaAsync" />
    /// - the versioned change with backfill of <c>UpdateComputedColumnFormula</c>. The lifecycle compares the normalised
    /// (physical) formula, so a seed that writes the live formula in its logical spelling changes nothing and is not
    /// reported. Every change is tried and recorded in <see cref="ArchiveFormulaChanges" />.
    /// </summary>
    private async Task ApplyArchiveFormulaChangesAsync()
    {
        var pending = _pendingFormulaChanges.ToArray();
        _pendingFormulaChanges.Clear();

        foreach (var (archiveRtId, archiveName, change) in pending)
        {
            try
            {
                var job = await _archiveLifecycle!.EnqueueUpdateComputedColumnFormulaAsync(
                    archiveRtId, change.Name, change.Formula).ConfigureAwait(false);
                if (job == null)
                {
                    // Unchanged after normalisation (or no job store wired): nothing was queued.
                    logger.LogDebug(
                        "Import found the formula of computed column '{Column}' on archive {ArchiveRtId} unchanged after normalisation",
                        change.Name, archiveRtId);
                    continue;
                }

                _archiveFormulaChanges.Add(new RtImportComputedFormulaChange(
                    archiveRtId, archiveName, change.Name, change.Formula, job.RtId, null));
                logger.LogInformation(
                    "Import queued the formula change of computed column '{Column}' on activated archive {ArchiveRtId} as job {JobId}",
                    change.Name, archiveRtId, job.RtId);
            }
            catch (Exception ex)
            {
                _archiveFormulaChanges.Add(new RtImportComputedFormulaChange(
                    archiveRtId, archiveName, change.Name, change.Formula, null, ex.Message));
                logger.LogError(ex,
                    "Import could not change the formula of computed column '{Column}' on activated archive {ArchiveRtId}",
                    change.Name, archiveRtId);
            }
        }
    }

    /// <summary>
    /// Converts a value read from the repository into the shape the transport container expects
    /// (AB#4784).
    ///
    /// The two shapes coincide for every scalar attribute type, which is why the raw assignment
    /// this replaces worked for the overwhelming majority of runtime-state attributes. Records do
    /// not coincide: the repository holds <see cref="RtRecord" />, the transport container holds
    /// <see cref="RtRecordTcDto" />, and handing the former to the latter made the import throw an
    /// <see cref="InvalidCastException" /> further down in <see cref="AssignAttributes{TKey}" /> —
    /// so the whole seed failed on any tenant that already had a value.
    ///
    /// Deliberately NOT reusing <c>RtEntityToTcDtoConverter</c>: that one serves export, where it
    /// skips runtime-state attributes and may resolve enum keys to names. Both are wrong here.
    /// Preserving means carrying the existing value over verbatim, including nested runtime-state
    /// attributes — dropping one would silently lose data on the way through the import.
    /// </summary>
    internal static object? ToTransportValue(ICkCacheService cacheService, string tenantId, object? existingValue)
    {
        switch (existingValue)
        {
            case RtRecord record:
                return ToRecordTcDto(cacheService, tenantId, record);
            // Covariance makes any List<RtRecord> an IEnumerable<object?>. A string is
            // IEnumerable<char>, not IEnumerable<object?>, so it cannot be caught here by accident.
            case IEnumerable<object?> items:
                return items.Select(item => ToTransportValue(cacheService, tenantId, item)).ToList();
            default:
                return existingValue;
        }
    }

    /// <summary>
    /// Repository record to transport record, recursively. Enum values are carried over as their
    /// numeric key without translation — <see cref="AssignAttributes{TKey}" /> accepts key or name.
    /// </summary>
    internal static RtRecordTcDto ToRecordTcDto(ICkCacheService cacheService, string tenantId, RtRecord record)
    {
        var recordGraph = cacheService.GetRtCkRecord(tenantId, record.CkRecordId);
        var dto = new RtRecordTcDto { CkRecordId = recordGraph.CkRecordId.ToRtCkId() };

        foreach (var attributeGraph in recordGraph.AllAttributesByName.Values)
        {
            if (!record.Attributes.TryGetValue(attributeGraph.AttributeName, out var value))
            {
                continue;
            }

            dto.Attributes.Add(new RtAttributeTcDto
            {
                Id = attributeGraph.CkAttributeId.ToRtCkId(),
                Value = attributeGraph.ValueType == AttributeValueTypesDto.Secret
                    ? AsStoredSecret(value)
                    : ToTransportValue(cacheService, tenantId, value)
            });
        }

        return dto;
    }

    private Func<RtCkId<CkRecordId>, CkRecordGraph?> ResolveRecordFunc(string tenantId)
    {
        return id => cacheService.TryGetRtCkRecord(tenantId, id, out var graph) ? graph : null;
    }

    /// <summary>
    /// AB#8141: the records of the tenant that derive (directly or further down) from a record, computed lazily on the first
    /// call from <see cref="CkRecordGraph.BaseRecords" /> (the full base chain of every record).
    /// <see cref="CkRecordGraph.DerivedRecords" /> is not filled by the CK resolver and cannot be used.
    /// </summary>
    private Func<RtCkId<CkRecordId>, IEnumerable<CkRecordGraph>> DerivedRecordsFunc(string tenantId)
    {
        ILookup<string, CkRecordGraph>? byBase = null;
        return id =>
        {
            byBase ??= cacheService.GetCkRecords(tenantId)
                .SelectMany(record => record.BaseRecords.Select(b => (Base: b.BaseCkRecordId.ToRtCkId().FullName, record)))
                .ToLookup(x => x.Base, x => x.record, StringComparer.Ordinal);
            return byBase[id.FullName];
        };
    }

    /// <summary>
    /// AB#5532: true when the record (or a nested record attribute of it) declares a Secret member (AB#8141:
    /// with <c>includeMethodOnlyMembers</c> also a member that only a CK method may write). With
    /// <paramref name="derivedRecords" /> the records derived from it (and from every nested record) count too: a record value
    /// may hold a derived record, whose members are what is stored.
    /// </summary>
    internal static bool RecordHasSecretMembers(CkRecordGraph? recordGraph,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, HashSet<string> visiting,
        bool includeMethodOnlyMembers = false,
        Func<RtCkId<CkRecordId>, IEnumerable<CkRecordGraph>>? derivedRecords = null)
    {
        if (recordGraph == null || !visiting.Add(recordGraph.CkRecordId.ToString()))
        {
            return false;
        }

        foreach (var member in recordGraph.AllAttributes.Values)
        {
            if (member.ValueType == AttributeValueTypesDto.Secret ||
                (includeMethodOnlyMembers && !member.IsWritableOutsideMethod))
            {
                return true;
            }

            if (member.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray &&
                member.ValueCkRecordId != null &&
                RecordHasSecretMembers(resolveRecord(member.ValueCkRecordId.ToRtCkId()), resolveRecord, visiting,
                    includeMethodOnlyMembers, derivedRecords))
            {
                return true;
            }
        }

        if (derivedRecords != null)
        {
            foreach (var derived in derivedRecords(recordGraph.CkRecordId.ToRtCkId()))
            {
                if (RecordHasSecretMembers(derived, resolveRecord, visiting, includeMethodOnlyMembers, derivedRecords))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// AB#5532 (concept §4.6, §6): blueprint re-apply must keep stored secrets inside seed-owned records.
    /// For every Secret member of a seed record whose value is not set (<c>null</c>, <c>""</c>), the
    /// stored value of the element with the same record key (record arrays) or of
    /// the stored record (single record, by position) is carried into the import model, typed as
    /// stored (<see cref="AsStoredSecret" />). Nested records are walked the same way. Returns the
    /// number of carried values. Pure apart from the injected resolver.
    /// </summary>
    /// <remarks>
    /// <para>
    /// AB#8141: with <paramref name="convertProtected" /> (the caller path of <c>ImportRt</c> only) the walk also carries the
    /// stored value of every record member that only a CK method may write (<c>access: MethodOnly</c> or <c>Hidden</c>,
    /// <c>!IsWritableOutsideMethod</c>) into the seed record, whatever the seed says - the record-member counterpart of the
    /// AB#8059 omission rule: the Upsert replaces the whole record, so an omitted member would be lost. Elements are matched
    /// as for secrets (single record by position, record array by the record key; an element without a stored counterpart is
    /// new and has nothing to keep). A record array whose record declares no record key, or whose key member is itself not
    /// writable outside a method, cannot be matched: the import is refused (message 141) when the seed holds an element and a
    /// stored element holds a value in such a member. Removing an element or omitting the whole record attribute still removes
    /// its members. <paramref name="convertProtected" /> turns a repository-shaped value into its transport shape (production:
    /// <see cref="ToTransportValue" />).
    /// </para>
    /// </remarks>
    /// <exception cref="ExchangeException">
    /// Message 141: a stored protected member value of a record array without a usable record key would be dropped.
    /// </exception>
    internal static int PreserveSecretRecordMembers(RtEntityTcDto modelEntity, RtEntity existing,
        IReadOnlyList<CkTypeAttributeGraph> secretRecordAttributes,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, Func<object?, object?>? convertProtected = null)
    {
        var preserved = 0;
        var carry = convertProtected == null ? null : new ProtectedMemberCarry(modelEntity, convertProtected);
        foreach (var attribute in secretRecordAttributes)
        {
            var modelAttribute = modelEntity.Attributes.FirstOrDefault(a => a.Id.Equals(attribute.CkAttributeId));
            if (modelAttribute?.Value == null ||
                !existing.Attributes.TryGetValue(attribute.AttributeName, out var storedValue) || storedValue == null)
            {
                continue;
            }

            preserved += PreserveSecretMembersInValue(modelAttribute.Value, storedValue, attribute.ValueType,
                resolveRecord, carry, attribute.AttributeName);
        }

        return preserved;
    }

    /// <summary>AB#8141: what the caller path needs to carry protected members and to name a refusal.</summary>
    private sealed record ProtectedMemberCarry(RtEntityTcDto Entity, Func<object?, object?> Convert);

    private static int PreserveSecretMembersInValue(object seedValue, object storedValue,
        AttributeValueTypesDto valueType, Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord,
        ProtectedMemberCarry? carry, string path)
    {
        if (valueType == AttributeValueTypesDto.Record)
        {
            return seedValue is RtRecordTcDto seedRecord && storedValue is RtRecord storedRecord
                ? PreserveSecretMembersInRecord(seedRecord, storedRecord, resolveRecord, carry, path)
                : 0;
        }

        if (seedValue is not IEnumerable seedElements || seedValue is string ||
            storedValue is not IEnumerable storedEnumerable || storedValue is string)
        {
            return 0;
        }

        var storedElements = storedEnumerable.OfType<RtRecord>().ToList();
        var preserved = 0;
        var index = -1;
        foreach (var element in seedElements)
        {
            index++;
            if (element is not RtRecordTcDto seedRecord)
            {
                continue;
            }

            var elementPath = $"{path}[{index}]";
            var graph = seedRecord.CkRecordId == null ? null : resolveRecord(seedRecord.CkRecordId);
            var keyMember = graph?.RecordKey == null ? null : graph.AllAttributesByName.GetValueOrDefault(graph.RecordKey);
            // AB#8141: a key the caller may not write cannot identify an element of the seed.
            if (graph?.RecordKey == null || keyMember == null || (carry != null && !keyMember.IsWritableOutsideMethod))
            {
                if (carry != null)
                {
                    EnsureNoStoredProtectedValue(storedElements, resolveRecord, carry, elementPath);
                }

                continue;
            }

            var seedKey = seedRecord.Attributes.FirstOrDefault(a => a.Id.Equals(keyMember.CkAttributeId))?.Value;
            if (seedKey == null)
            {
                continue;
            }

            var counterpart = storedElements.FirstOrDefault(stored =>
                stored.Attributes.TryGetValue(graph.RecordKey, out var storedKey) && storedKey != null &&
                SecretWriteNormalizer.RecordKeyEquals(seedKey, storedKey));
            if (counterpart != null)
            {
                preserved += PreserveSecretMembersInRecord(seedRecord, counterpart, resolveRecord, carry, elementPath);
            }
        }

        return preserved;
    }

    private static int PreserveSecretMembersInRecord(RtRecordTcDto seedRecord, RtRecord storedRecord,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, ProtectedMemberCarry? carry, string path)
    {
        var graph = seedRecord.CkRecordId == null ? null : resolveRecord(seedRecord.CkRecordId);
        if (graph == null)
        {
            return 0;
        }

        var preserved = 0;
        foreach (var member in graph.AllAttributes.Values)
        {
            if (!storedRecord.Attributes.TryGetValue(member.AttributeName, out var storedMember) ||
                storedMember == null)
            {
                continue;
            }

            var seedMember = seedRecord.Attributes.FirstOrDefault(a => a.Id.Equals(member.CkAttributeId));

            // AB#8141: only a CK method writes this member, so the caller's record never carries it (an explicit value was
            // refused by the access preflight, message 139); the stored value goes into the written record.
            if (carry != null && !member.IsWritableOutsideMethod)
            {
                var carried = member.ValueType == AttributeValueTypesDto.Secret
                    ? AsStoredSecret(storedMember)
                    : carry.Convert(storedMember);
                if (seedMember == null)
                {
                    seedRecord.Attributes.Add(new RtAttributeTcDto { Id = member.CkAttributeId.ToRtCkId(), Value = carried });
                }
                else
                {
                    seedMember.Value = carried;
                }

                preserved++;
                continue;
            }

            if (member.ValueType == AttributeValueTypesDto.Secret)
            {
                if (seedMember != null && !SecretWriteNormalizer.IsNotSetValue(seedMember.Value))
                {
                    continue;
                }

                if (seedMember == null)
                {
                    seedRecord.Attributes.Add(new RtAttributeTcDto
                    {
                        Id = member.CkAttributeId.ToRtCkId(),
                        Value = AsStoredSecret(storedMember)
                    });
                }
                else
                {
                    seedMember.Value = AsStoredSecret(storedMember);
                }

                preserved++;
                continue;
            }

            if (member.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray &&
                seedMember?.Value != null)
            {
                preserved += PreserveSecretMembersInValue(seedMember.Value, storedMember, member.ValueType,
                    resolveRecord, carry, $"{path}.{member.AttributeName}");
            }
        }

        return preserved;
    }

    /// <summary>
    /// AB#8141: the elements of a record array cannot be matched (no usable record key), so a stored value of a member that
    /// only a CK method may write would be dropped by the replace. Refuses the import (message 141) instead of losing it.
    /// Nested records of the stored elements are searched too.
    /// </summary>
    private static void EnsureNoStoredProtectedValue(IReadOnlyList<RtRecord> storedElements,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, ProtectedMemberCarry carry, string path)
    {
        foreach (var storedElement in storedElements)
        {
            var member = FindStoredProtectedMember(storedElement, resolveRecord, []);
            if (member != null)
            {
                var ckTypeId = carry.Entity.CkTypeId?.SemanticVersionedFullName ?? string.Empty;
                throw ExchangeException.RecordMemberNotPreservable([
                    MessageCodes.RtRecordMemberNotPreservable($"{ckTypeId}@{carry.Entity.RtId}", carry.Entity.RtId,
                        ckTypeId, $"{path}.{member}")
                ]);
            }
        }
    }

    private static string? FindStoredProtectedMember(RtRecord record,
        Func<RtCkId<CkRecordId>, CkRecordGraph?> resolveRecord, HashSet<string> visiting)
    {
        var graph = record.CkRecordId == null ? null : resolveRecord(record.CkRecordId);
        if (graph == null)
        {
            return null;
        }

        // The set is the current recursion path (cycle guard), not a global "seen" set: sibling records of the same
        // record type must each be inspected.
        var recordId = graph.CkRecordId.ToString();
        if (!visiting.Add(recordId))
        {
            return null;
        }

        try
        {
            foreach (var member in graph.AllAttributes.Values)
            {
                if (!record.Attributes.TryGetValue(member.AttributeName, out var value) || value == null)
                {
                    continue;
                }

                if (!member.IsWritableOutsideMethod)
                {
                    return member.AttributeName;
                }

                var nested = value is RtRecord single
                    ? [single]
                    : value is IEnumerable many && value is not string
                        ? many.OfType<RtRecord>().ToList()
                        : new List<RtRecord>();
                foreach (var nestedRecord in nested)
                {
                    if (FindStoredProtectedMember(nestedRecord, resolveRecord, visiting) is { } inner)
                    {
                        return $"{member.AttributeName}.{inner}";
                    }
                }
            }

            return null;
        }
        finally
        {
            visiting.Remove(recordId);
        }
    }

    /// <summary>
    /// AB#5532: a value read from a Secret slot, typed as stored - <see cref="RtSecretValue" /> passes
    /// through, a plain string becomes <see cref="RtSecretValue.LegacyPlaintext" />.
    /// </summary>
    internal static object? AsStoredSecret(object? storedValue)
    {
        return storedValue is string legacy ? RtSecretValue.LegacyPlaintext(legacy) : storedValue;
    }

    /// <summary>
    /// The attributes of a CK type whose value the TENANT owns, i.e. the ones an Upsert must not
    /// overwrite with the seed's value: every effective ownership except
    /// <see cref="AttributeOwnershipDto.SeedOwned"/> (AB#5187). The effective value already has the
    /// per-assignment override applied (<see cref="CkTypeAttributeGraph.Ownership"/>), so a shared
    /// definition can be preserved on one type and seed-managed on another.
    /// </summary>
    /// <remarks>
    /// Granularity is unchanged from the <c>isRuntimeState</c> era and deliberate rather than
    /// inherited: only top-level type attributes are inspected (<c>AllAttributes</c>, which
    /// includes inherited ones). Record MEMBERS are never inspected — a record-valued attribute is
    /// preserved as one unit, verbatim including its nested values — which is the opposite of the
    /// export side, where <c>RtEntityToTcDtoConverter</c> recurses and evaluates each member. The
    /// two granularities are correct for what each does: preservation replaces a whole attribute
    /// value in the incoming model, export decides per emitted field.
    /// </remarks>
    internal static List<CkTypeAttributeGraph> SelectPreservedAttributes(CkTypeWithAttributesGraph ckTypeGraph)
    {
        return ckTypeGraph.AllAttributes.Values
            .Where(a => a.Ownership.IsPreservedOnUpsert())
            .ToList();
    }

    /// <summary>
    /// Whether the value of the import lands in <paramref name="attribute" /> although the stored entity has one: the
    /// runtime state of an archived entity. What it describes - the table of an archive, a deployment - may be gone since
    /// the entity was deleted, so an archive would come back Activated without a table. What the tenant owns
    /// (<see cref="AttributeOwnershipDto.TenantOwned" />, <see cref="AttributeOwnershipDto.Secret" />) is kept for an
    /// archived entity too. The blueprint backup uses the same rule, so it saves the values that are lost this way.
    /// </summary>
    internal static bool TakesRuntimeStateOfImport(CkTypeAttributeGraph attribute, RtEntity stored)
        => stored.RtState == RtState.Archived && attribute.Ownership == AttributeOwnershipDto.RuntimeState;

    /// <summary>
    /// The attributes a seed may change but not blank (AB#6313): every effective
    /// <see cref="AttributeOwnershipDto.SeedOwned"/> attribute except Secret-typed ones. Complement of
    /// <see cref="SelectPreservedAttributes"/>.
    /// </summary>
    internal static List<CkTypeAttributeGraph> SelectGuardedAttributes(CkTypeWithAttributesGraph ckTypeGraph)
    {
        return ckTypeGraph.AllAttributes.Values
            .Where(a => !a.Ownership.IsPreservedOnUpsert())
            .ToList();
    }

    /// <summary>
    /// AB#6313 guard for seed-owned attributes: an attribute the blueprint owns may be changed by the
    /// seed, but a seed value that is empty or omitted never replaces a non-empty tenant value (the
    /// full <c>ReplaceOne</c> of an Upsert would clear it; see AB#6310 where an EDA adapter
    /// configuration was replaced by the empty seed skeleton). The decision per attribute is made by
    /// <see cref="SeedValueGuard.Decide"/>; this loop applies it in place and returns what it found.
    /// Under <see cref="RtImportBlankingPolicy.Keep"/> the existing value is carried into the model
    /// (injected when the seed omits the attribute); under <see cref="RtImportBlankingPolicy.Allow"/>
    /// the model stays untouched and the blanking is only reported.
    /// </summary>
    /// <returns>One entry per blanked attribute, applied or not.</returns>
    internal static IReadOnlyList<RtImportGuardEntry> GuardSeedOwnedAttributesForEntity(
        RtEntityTcDto modelEntity,
        RtEntity existing,
        IReadOnlyList<CkTypeAttributeGraph> seedOwnedAttributes,
        Func<object?, object?> convertValue,
        RtImportBlankingPolicy policy,
        IReadOnlyCollection<RtImportBlankingConfirmation>? confirmedBlankings = null)
    {
        var entries = new List<RtImportGuardEntry>();
        // AB#6315: detection is shared with the blueprint update preview (SeedBlankingDetector).
        foreach (var finding in SeedBlankingDetector.Detect(modelEntity, existing, seedOwnedAttributes))
        {
            var attr = finding.Attribute;
            var allow = policy == RtImportBlankingPolicy.Allow ||
                        (confirmedBlankings?.Any(c => c.RtId.Equals(modelEntity.RtId) &&
                                                      string.Equals(c.AttributeName, attr.AttributeName,
                                                          StringComparison.OrdinalIgnoreCase)) ?? false);
            if (!allow)
            {
                var modelAttr = modelEntity.Attributes.FirstOrDefault(a => a.Id.Equals(attr.CkAttributeId));
                if (modelAttr == null)
                {
                    modelEntity.Attributes.Add(new RtAttributeTcDto
                    {
                        Id = attr.CkAttributeId.ToRtCkId(),
                        Value = convertValue(finding.ExistingValue),
                    });
                }
                else
                {
                    modelAttr.Value = convertValue(finding.ExistingValue);
                }
            }

            entries.Add(new RtImportGuardEntry(modelEntity.RtId, modelEntity.CkTypeId, attr.AttributeName,
                finding.Reason, allow));
        }

        return entries;
    }

    /// <summary>
    /// Per-entity preserve loop. For each <paramref name="flaggedAttributes"/> entry that has a
    /// value on <paramref name="existing"/>, carries that value into <paramref name="modelEntity"/>
    /// in place: when the import model declares the attribute its imported value is overwritten,
    /// and when the import model omits it the attribute is ADDED with the existing value (AB#5232).
    /// The Upsert is a full <c>ReplaceOne</c>, so an omitted attribute would otherwise be cleared —
    /// and omission is the NORMAL seed shape for engine-owned bookkeeping like
    /// <c>RollupArchive.LastAggregatedBucketEnd</c> (null before the first run, so blueprint authors
    /// never declare it); clearing it made the rollup orchestrator skip the rollup forever after
    /// every <c>InstallBlueprint -f</c>. Returns the count of attributes preserved. Pure function so
    /// it can be unit-tested without mocking the repository / cache surface.
    /// </summary>
    /// <param name="modelEntity">The imported entity whose values are overwritten in place.</param>
    /// <param name="existing">The entity as it currently stands on the tenant.</param>
    /// <param name="flaggedAttributes">The attributes of this type flagged <c>isRuntimeState</c>.</param>
    /// <param name="convertValue">
    /// Turns a repository-shaped value into its transport shape. Injected rather than called
    /// directly so this stays a pure function; production passes <see cref="ToTransportValue" />,
    /// which needs the CK cache and the tenant id.
    /// </param>
    internal static int PreserveAttributesForEntity(
        RtEntityTcDto modelEntity,
        RtEntity existing,
        IReadOnlyList<CkTypeAttributeGraph> flaggedAttributes,
        Func<object?, object?> convertValue)
    {
        var preserved = 0;
        foreach (var flaggedAttr in flaggedAttributes)
        {
            if (!existing.Attributes.TryGetValue(flaggedAttr.AttributeName, out var existingValue))
            {
                // Existing entity doesn't have a value for this attr (e.g. the attr was just added
                // in this CK bump on a pre-existing entity); fall through to the imported value so the
                // new attr lands with its imported default (when the model declares one).
                continue;
            }

            if (flaggedAttr.ValueType == AttributeValueTypesDto.Secret)
            {
                // AB#5532: a stored secret is carried over as what it is. A plain string read from a
                // Secret slot is a LEGACY value (clear text or enc:v1) - handing it on as a string would
                // make the import treat it as new input and encrypt an enc:v1 envelope a second time.
                existingValue = AsStoredSecret(existingValue);
            }

            var modelAttr = modelEntity.Attributes.FirstOrDefault(a =>
                a.Id.Equals(flaggedAttr.CkAttributeId));
            if (modelAttr == null)
            {
                // The import model omits this preserved attribute but the tenant has a value.
                // The Upsert is a full ReplaceOne, so doing nothing here would CLEAR the existing
                // value (AB#5232: blueprint re-apply nulled RollupArchive.LastAggregatedBucketEnd
                // and the orchestrator skipped the rollup forever). Inject the existing value into
                // the model so the replace carries it forward.
                modelEntity.Attributes.Add(new RtAttributeTcDto
                {
                    Id = flaggedAttr.CkAttributeId.ToRtCkId(),
                    Value = convertValue(existingValue),
                });
                preserved++;
                continue;
            }

            modelAttr.Value = convertValue(existingValue);
            preserved++;
        }
        return preserved;
    }
}