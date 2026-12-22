---
description: Run-time semantics: SetValue null, load by rtId, formula errors, enum import, delete as archive, record-array item update, rtVersion, unacknowledged writes.
applies_to: src/Runtime.Contracts/Rt*.cs, src/Runtime.Contracts/Unack*.cs, src/Runtime.Engine.Formulas/**, src/Runtime.Engine/Repos*/**
---

# Runtime write and read semantics

## `RtPathEvaluator.SetValue` and explicit null

A `null` on an **optional** enum attribute sets it to null; on a **required** enum (`isOptional: false`) it is refused
with an `InvalidPathException` that names the path, before anything is changed. A `null` on a sub-path of a record that
does not exist yet (`Amount.Value` without `Amount`) is dropped by default (query-row cells must not create empty
records); the overloads with `RtPathNullHandling.CreateMissingRecords` create the record with that member explicitly null
(used by the mesh adapter's `CreateUpdateInfo@1`, so an explicit null reaches an archive as null). Rules and
table: see "`RtPathEvaluator.SetValue`: values, explicit null and missing" below. Tests: `RtPathEvaluatorTests`, region `SetValue explicit null`.

## Load by rtId to use it: archived counts as not found

The default delete archives an entity (`rtState = Archived`, the document stays). List queries filter archived entities,
but `IRuntimeRepository.GetRtEntityByRtIdAsync` returns the document whatever its state, and some callers rely on that
(restore, history, import) - its state semantics stay unchanged (it applies the caller's data-permission read filter
since AB#11227, see `data-permissions.md`). A caller that loads an entity by rtId in order to **use** it
(execute a persisted query, run a configuration) calls `RuntimeRepositoryExtensions.GetActiveRtEntityByRtIdAsync`
(`Runtime.Contracts/Repositories`, generic by `OctoObjectId` and by `RtEntityId`) instead: `null` for a missing or an archived
entity; an entity without `rtState` (written before it existed) counts as active. It is an extension method, not an interface
member, so engine-mongodb and other implementers need no change. Users: asset-repo `PersistedQueryLookup`, mesh-adapter
`GetQueryById@1`, the MCP persisted-query tools. Tests: `RuntimeRepositoryExtensionsTests`.

## Formula engine: parse once, never NULL for an exception

`FormulaEngine` (Runtime.Engine.Formulas) caches a parsed mXparser expression per thread and formula (`FormulaShape`, one
`PreparedFormula` per set of identifiers the values supply) and only sets argument values per call; a fresh expression per row
cost ~200 KiB and ran a 2 M-row backfill on prod-1 out of memory. Rules: bind only names that occur in the formula (own
identifier scan, not mXparser's missing-argument list); an exception thrown inside `calculate()` becomes
`FormulaEvaluationException` (never NaN/NULL). **mXparser stays pinned to 4.4.2**: the last Simplified-BSD version;
4.4.3+/5.x/6.x are dual-licensed and Meshmakers holds no commercial licence — never upgrade it, never call a `License.iConfirm*`
method (`MxParser_IsTheLastBsdLicensedVersion` fails on an upgrade). 4.4.2 needs no periodic re-parse (6.1.1 leaked ~400 B per
`if` evaluation) and writes no licence warning. Repair of an
active computed column: `IArchiveLifecycleService.RepairComputedColumnAsync` (job marker `computed-column:repair:<name>`, run by
the backfill drain). Details: `docs/concept-computed-columns.md` §8.3b. Tests: `FormulaEngineReuseTests`, `ComputedColumnRepairJobTests`.

## Extensible Enum Import

Enums marked `isExtensible: true` allow runtime additions via the customize-API. When a new
CK model version is imported, custom extension values are preserved into the new model
revision; if a custom value collides with a CK-defined value on the same numeric key, the
custom value takes precedence and the collision is reported via `ICkModelImportAuditTrail`
so it appears in the platform event log. The preservation/override logic itself lives in the
MongoDB layer (`DatabaseCkModelRepository.PreserveExtensibleEnumValues`); the engine layer
owns the audit-trail contract and a logging default.

## Delete is Archive by default; importing an archived entity again

`DeleteStrategies.Archive` is the default of `DeleteOptions`, `BulkOperationOptions` and the GraphQL delete: the
runtime entity only gets `RtState = Archived`, the document keeps its `_id` (= rtId). Only `DeleteStrategies.Erase`
removes it. What happens to the associations:

| Strategy | Entity | Its associations (as origin and as target) |
|---|---|---|
| `Archive` | stays, `RtState = Archived` | removed (hard delete), also for readers with `includeArchived` |
| `Erase` | removed | removed |

An archived entity therefore has no associations; a re-import of the same rtId creates the associations its model
names (below). The graph rule engine collects every association of a deleted entity
(`GraphRuleEngine.ValidateCkModel`) and `BulkRtMutation` removes them after the entity write, for both strategies.
After that it removes every association still stored with a deleted entity as origin or target
(`DeleteRemainingAssociationsOfDeletedEntitiesAsync`): an association another writer stores between the rule engine's
read and the delete is removed too, so no active association - which would still count for role and data-permission
evaluation - points at a deleted entity (AB#10866; before, an archive delete archived such an association and an erase
kept it). This step has no state filter: archived associations of the deleted entity (written by an import, below,
or by older versions) are removed as well. In a MongoDB transaction both reads see the transaction's snapshot: an association another writer commits
after that snapshot is not seen and stays. Tests: `ArchiveDeleteAssociationsTests` (engine, local directory repository,
including an association written after the rule engine's read; engine-mongodb, MongoDB). Exception: an import of a
runtime model whose entity carries `rtState: Archived` still writes that entity's associations with
`RtState = Archived` (`ImportRtModelCommand`).

Consequences for imports (`ImportStrategy` / `BulkInsertStrategies`):

- `Insert` (`octo-cli ImportRt` default) replaces an ARCHIVED document with the same rtId (active again); an ACTIVE one
  still fails, with a message naming index and state. `Upsert` (`-w`) replaces in any case; over an archived entity it
  keeps the tenant-owned values, secrets and creation stamp and takes the runtime state from the import
  ([runtime-state-preservation.md](runtime-state-preservation.md), "An archived entity").
- Business keys: declare them `UniqueNotDeleted`; a plain `Unique` CK index also blocks the value of an archived
  entity (unchanged CK behaviour).
- The implementation is `MongoDbDataSourceCollection.BulkImportAsync` in `octo-construction-kit-engine-mongodb`
  (details and tests there, section "Re-importing an archived entity"). `LocalDataSourceCollection` (dev-only local
  directory repository) still treats every existing id as taken.

## An association is stored once; a delete removes every copy

Invariant: a revoked association has no remaining copy. Roles and data permissions are evaluated as sets, so a second
stored document of the same association (origin, role, target) would keep a revoked role or permission effective.

- `ApplyChanges` with `AssociationModOptionsDto.Delete` deletes **every** stored document of the association, not only
  the first one (`GraphRuleEngine.ValidateAssociationsToDelete`). An entity delete removed every copy before.
  Exception: `LocalRepositoryDataSource` (dev-only local directory repository) looks up one stored copy per
  association, so a duplicate there loses only one copy per delete; no service uses it.
- A create of an association that is already stored (once or more) answers `AssociationAlreadyExists` (message 16,
  thrown as `RuntimeRepositoryException`); it no longer fails with an `ArgumentException` when the association is stored
  twice.
- A batch that names the same create or delete twice is applied once: one copy is stored, and the cardinality checks
  count it once.
- The store enforces uniqueness from the `octo-construction-kit-engine-mongodb` release that ships with this change
  (its CHANGELOG): a unique index on the active association documents, and a bulk import skips stored associations with
  either `BulkInsertStrategies` value. Duplicates written before the index existed are removed by its explicit
  deduplication (`ITenantContext.DeduplicateRtAssociationsAsync`). `LocalDataSourceCollection` (dev-only local directory
  repository) has no such index.
- A mandatory to-one role (multiplicity One) whose association is stored twice is guarded like one stored once: the
  stored count says "Many", so - when the batch creates no edge of that role - the engine reads the stored edges of
  the role and refuses the delete (message 13, cardinality violation on delete) when the batch deletes all of them.
  The check fails closed: when that read finds no stored edge although the count said "Many" (a concurrent delete or an
  inconsistent read), the delete is refused as well. The read is unpaged, so it sees every stored copy.
  Edges removed by an entity delete in the same batch are not part of this check (as for a role stored once, an
  entity delete cascades without a cardinality check).

## Association records of several origins

`IRuntimeRepository.GetRtAssociationsAsync(session, rtEntityIds, RtAssociationExtendedQueryOptions)` returns one result
set per origin. The records of an origin are filtered by direction, role, related CK type, related entity and archive
state; for `GraphDirections.Any` the inbound records come first, then the outbound ones. Within a direction the records
keep the order of the store. Three forms:

- **`Take` not set:** every matching record of every origin is loaded (callers that need all of them). `Skip` is
  applied in memory.
- **`Take = 0` (count only):** the records of every origin are counted in the store (grouped by origin, inbound and
  outbound summed for `Any`); no record is loaded. Each result set has the total and no item.
- **`Take > 0` (a page):** the data source returns, per origin, the total and at most `Skip + Take` records; the page
  (`Skip`, then `Take`) is cut from those. For `Any` the outbound limit of an origin is what its inbound records left of
  `Skip + Take`, so the page of an origin is cut from at most `Skip + Take` records. Items, order and totals are those of
  the form without `Take` paged in memory.

The per-origin limit runs through the protected virtual `RepositoryDataSource.GetRtAssociationParentPagesAsync`: one
call per CK type of the origins and direction. The base implementation enumerates the matching records and keeps the
first ones of each origin (the local directory repository); the MongoDB data source overrides it with one aggregate that
holds at most n records per origin (`octo-construction-kit-engine-mongodb`). n is one constant per aggregate: the largest
limit of the origins of the call, at most `Skip + Take`. An origin with a smaller limit (the outbound records of `Any`)
returns up to n records too and is cut to its own limit when the result is read; an origin with limit 0 returns none. So
an origin transfers at most `Skip + Take` records per direction, for `Any` up to `2 × (Skip + Take)`.

## Atomic update of one RecordArray item

Problem: pipelines that read an entity, change one item of a `RecordArray` in memory and write the whole array back lose
updates under parallel execution (two writers read the same baseline, the later write overwrites the other item).
`$set attributes.<name>` per attribute makes scalar attributes safe, but a RecordArray is always replaced as a whole.

Contract (additive, no CK model or meta-model change): `IEntityUpdateInfo<TEntity>.RecordArrayItemUpdates`
(`IReadOnlyCollection<RtRecordArrayItemUpdate>?`, default `null`) and the factory
`EntityUpdateInfo<TEntity>.CreateRecordArrayItemUpdate(rtEntityId, rtEntity, itemUpdates)`.
`RtRecordArrayItemUpdate` = RecordArray attribute name, match member, match value and member -> value pairs (names PascalCase).
The info serialises the list only when set (Newtonsoft and System.Text.Json), so the wire shape of every existing info is unchanged.

Semantics:
- **One atomic statement, no read, no version check, no retry.** The persistence layer writes the item members with one update
  (MongoDB: `$set attributes.<arr>.$[iN].attributes.<member>` with `arrayFilters` on the match member, see octo-construction-kit-engine-mongodb). Updates of different items never interfere; updates of the same item keep the last write.
- **Use it** when several writers change different items of the same RecordArray of one entity in parallel (e.g. one
  `DataPoint` per state in `Loxone/Control.States`). **Do not use it** to replace or reorder the array, to add or remove items
  (use a whole-value update), or when a single writer owns the entity.
- `RtEntity` of the info carries regular attribute updates that go out in the **same** statement; it may carry none. A whole-value
  update of the SAME RecordArray in the same info is refused as ambiguous.
- **Validation** (`RecordArrayItemUpdateValidator`, run by `EntityRuleEngine`, message 25/26): mod option Update only; the attribute
  must be a `RecordArray`; the match member and members must exist in the record (or a derived record); the match member must be
  String, Integer, Integer64 or Enum and cannot be written by the item update; members must be scalar (String, Integer, Integer64,
  Double, Boolean, DateTime, DateTimeOffset, TimeSpan, Enum); **`Secret` members are refused** (message 26); values are converted to the
  member's CLR type and refused when they do not fit (a String member takes text and renders numbers, booleans and dates
  as text - ISO-8601 for dates - because the pipeline data context turns ISO-8601 text into `DateTime`). Entries for the same item
  are merged, the last value wins.
- **No match** (message 27, a *warning* in the caller's `OperationResult`, no exception, no `rtVersion` bump): when the info carries
  no regular attribute and no item matches - or the entity does not exist. Items that miss while others match are silent no-ops
  (a single statement cannot say which one missed). With regular attributes in the info they are written regardless and a
  missing entity is an error as for any update.
- **Permissions** are those of a regular update of the entity: `DataPermissionWriteGuard` judges the info (write, visibility, owner,
  blueprint lock) by entity id, regardless of how the write is expressed.
- **Not covered**: display-name/description rules that reference the RecordArray are not recomputed by an item update (the stored entity
  is not read); `IBulkRtMutation.ApplyChangesAsync(..., OperationResult)` is the overload that reports the warning (the
  repository's `ApplyChangesAsync` passes its `OperationResult` through).
- Tests: `RecordArrayItemUpdateRuleEngineTests`, `BulkRtMutationRecordArrayItemTests` (this repo); the real-MongoDB concurrency test
  lives in engine-mongodb.

## Expected rtVersion - optimistic concurrency for update and replace

Problem: a service that reads an entity, changes it in memory and writes it back (identity's user store: `AccessFailedCount`,
finding L9) loses updates when two writers run in parallel - both read version n, the later write overwrites the other.
`AttributeNewerThanGuard` does not help: it compares a timestamp the caller writes, and it skips a rejected write silently.

Contract (additive; callers that pass nothing behave exactly as before):
- `EntityUpdateInfo<TEntity>.CreateUpdate(rtEntityId, rtEntity, ulong expectedRtVersion)` and
  `CreateReplace(rtEntityId, rtEntity, ulong expectedRtVersion)`; `IEntityUpdateInfo<TEntity>.ExpectedRtVersion` (`ulong?`, default
  `null`; serialised only when set, Newtonsoft and System.Text.Json).
- Repository shortcuts by id: `ReplaceOneRtEntityByIdAsync(session, [ckTypeId,] rtId, rtEntity, expectedRtVersion)` and
  `UpdateOneRtEntityByIdAsync(session, [ckTypeId,] rtId, rtEntity, expectedRtVersion)` (typed and untyped). Bulk: put several infos with
  an expected version into one `ApplyChangesAsync`.
- `IDataSourceCollection.UpdateOneIfVersionMatchesAsync` / `ReplaceByIdIfVersionMatchesAsync` (`bool`: `true` applied, `false` = the
  document exists with another version; a missing document keeps the backend's not-found error).

Semantics:
- The write applies only if the stored `rtVersion` equals the expected one; the stored version then becomes **expected + 1**
  (update: the usual `$inc`; replace: the engine sets `rtEntity.RtVersion = expected + 1` on the entity that is written - read it back
  from the entity after the call, and keep the version you passed if you retry).
- A mismatch is **`RtVersionConflictException`** (`RtEntityId`, `ExpectedRtVersion`), never a silent skip. Nothing is written for the
  conflicting entity. In a transactional session the exception rolls the transaction back as usual, so an `ApplyChangesAsync` batch is
  all-or-nothing there; without a transaction the entities before the conflicting one stay written.
- The caller's loop: read -> change -> write with the version read -> on `RtVersionConflictException` read again (new session /
  transaction) and repeat. Two writers need at most one retry.
- One mechanism per write: an expected version cannot be combined with `AttributeNewerThanGuard` or atomic RecordArray item
  updates (rule engine throws `RuntimeRepositoryException`), nor with a linked binary in the same update (the conflict would skip the
  entity write after the bytes were stored). A replace checks the stored version once before it touches
  linked binaries, so a replace that is bound to conflict does not delete them; the write itself repeats the check atomically.
- A replace **without** an expected version is unchanged: it writes the entity as given (including its own `RtVersion`) and does not
  increment. A writer that wants to be detected by guarded writers must therefore also use the expected version.
- `LocalDataSourceCollection` (dev-only) checks and applies in-process; the atomic MongoDB statement is in octo-construction-kit-engine-mongodb, "Expected rtVersion".
- Tests: `BulkRtMutationExpectedRtVersionTests` (this repo); the real-MongoDB tests (50 repeated parallel increments) live in
  engine-mongodb.

## Unacknowledged writes: one classification (rule R3)

`UnacknowledgedWriteClassifier.IsOutcomeUnknown(Exception?)` (`Runtime.Contracts`, public, static) answers whether an exception
says that a write may have taken effect without being acknowledged: a MongoDB write-concern error (`MongoWriteConcernException` -
except its subclass `MongoDuplicateKeyException`, a refused write -, `MongoWriteException` / `MongoBulkWriteException` carrying a
`WriteConcernError`, `ClientBulkWriteException` with a non-empty `WriteConcernErrors`) or the error label
`UnknownTransactionCommitResult`, anywhere in the inner-exception chain and in every inner exception of an `AggregateException`
(depth guard 32). A write error without a write-concern error (refused write, e.g. duplicate key) is not unknown. The driver
types are recognised by full name (`MongoDB.Driver*` namespaces) and the public members `WriteConcernError` / `ErrorLabels`, so
`Runtime.Contracts` keeps **no MongoDB reference** (pinned by a test). It is the single implementation for every host:
- `octo-common-services` CK method host: `CkMethodWriteOutcome` delegates to it (`METHOD_OUTCOME_UNKNOWN` + `correlationId`);
- pipeline hosts (mesh adapter `MeshAdapterTriggerContext` / `LeasedPipelineWorkItem`, SDK adapters `AdapterTriggerContext` in
  `octo-communication-sdk`): a failed execution is reported with `PipelineExecutionFailureKind.OutcomeUnknown` (octo-sdk
  `PipelineExecutionEndDto` / `LeaseResultDto`), which the communication controller stores on `PipelineExecution.FailureKind`
  and maps to `METHOD_OUTCOME_UNKNOWN` for pipeline methods.
Tests: `tests/Runtime.Engine.Tests/Persistence/UnacknowledgedWriteClassifierTests` build the real driver exceptions
(`MongoWriteFaults`; `MongoDB.Driver` is a **test-only** package reference of `Runtime.Engine.Tests`), so a rename in a driver
update turns them red.

## `RtPathEvaluator.SetValue`: values, explicit null and missing

`RtPathEvaluator.SetValue` writes a value into an entity or record along an attribute path
(`Designation`, `Amount.Value`, `RecordArrayTests[0].Designation`, `nav->Attr`). This section describes what
a `null` value does.

### Three cases

| Input | Result |
| ----- | ------ |
| a value | the attribute is set; records missing along the path are created |
| `null` | an explicit null, see below |
| nothing (the caller does not call `SetValue`) | the attribute stays missing |

A missing attribute and an attribute that holds `null` are different: an archive write keeps the
stored value of a missing column and clears a column that holds an explicit null.

### Explicit null on an enum attribute

- **Optional enum** (`isOptional: true` on the type or record assignment): `null` sets the attribute to null.
- **Required enum** (`isOptional: false`, the default): `null` is refused with an `InvalidPathException`
  `Path '<path>' cannot be set to null: the enum attribute '<name>' (CkEnumId '<id>') is not optional.`
  It is thrown before anything is changed, also before a missing record would be created.

Earlier every `null` on an enum failed with `Invalid enum value type ... 'null'`.
Other value types are unchanged: a `null` on them is written whatever `isOptional` says; the entity rule
engine checks required attributes when the entity is saved.

### Explicit null on a sub-path of a record that does not exist yet

`Amount.Value = null` while `Amount` is not set depends on the `RtPathNullHandling` argument:

| `RtPathNullHandling` | Result |
| -------------------- | ------ |
| `KeepMissingRecords` (default; the overloads without the argument) | nothing happens: `Amount` stays missing, so the null arrives as *missing* |
| `CreateMissingRecords` | `Amount` is created (as a value would create it) with `Value` explicitly null; its other members stay missing |

Why the default keeps the record missing: query-row creates and updates of the asset repository
(`QueryMapper`) send a cell for every column, and an empty cell must not create an empty record. A
record with only null members would also fail the required-member check of the rule engine on create.

Why `CreateMissingRecords` exists: a pipeline (`CreateUpdateInfo@1`) that sends an explicit null for
`Amount.Value` must reach the archive as null, not as missing. The caller opts in.

Not changed in either mode: a null on an existing record sets the member to null and keeps the other members;
a null whose missing parent is not a record that `SetValue` creates (a navigation without a target, a missing
record array, `RecordArrayTests[0].Member` or `RecordArrayTests.Member`) is dropped, and so is not refused on a
required enum either; a null on the record
attribute itself (`Amount = null`) sets the record to null.

Tests: `tests/Runtime.Engine.Tests/RtPathEvaluatorTests.cs`, region `SetValue explicit null`.
