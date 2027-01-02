# Changelog

Changes of the engine libraries (`Meshmakers.Octo.ConstructionKit.*`, `Meshmakers.Octo.Runtime.*`) that blueprint and model
authors or service owners need to know about. The CK models of this repository keep their own changelogs
(`src/SystemCkModel/ConstructionKit/CHANGELOG.md`, `src/StreamDataCkModel/ConstructionKit/CHANGELOG.md`). Versions are the libs
release tags (`r<X.Y.Z>`); entries without a release are listed under "Unreleased".

## Unreleased

### Changed

- **AB#11729** - bounded YAML loading. All YAML readers of the engines (CK models and elements, runtime models, blueprints, seeds,
  migrations, geometries) check a text before they load it: at most 99 nested sequences and mappings with aliases expanded, an
  alias only after its complete anchored node, scalar mapping keys, and at most 200,000 nodes or 20,000,000 characters added by
  aliases. A text without aliases has no size limit. A document outside the bounds is reported as message 180 (construction kit)
  or 28 (runtime) `YamlDocumentRefused`. Documents nested 65 to 99 levels, which the schema validation could not read before, are
  accepted. New public API: `YamlDocumentGuard`, `YamlDocumentRefusedException`. `YamlConverter.ToJsonNode` applies the same
  bounds. See `docs/ck-schema-and-json-serialization.md`, "Reading YAML within bounds".
- **AB#11739** - the script references of a CK migration stay inside the migrations folder. A `scriptPath` in
  `migration-meta.yaml` names a file in `migrations/` or a subfolder of it, with `/` or `\` between the folders; absolute paths,
  `.` and `..`, drives, links, device names and paths of more than 1024 characters are refused with the new message 185, by the same
  rules on Windows and Linux. At most 100 references that are not allowed or name a missing file are listed, message 188 counts the
  others. See `docs/ck-model-migrations.md`.

### Security

- **AB#11194** - `AiConfiguration`, `McpConfiguration` and `ServiceAccountConfiguration` of `System.Communication` are
  written only by `CommunicationManagement` or `TenantManagement`, always enforced: the default writer rule's mode
  settings cannot relax these three entries, every rule carries them, and a configured writer set for them only narrows
  that pair. A holder of `Development` or `DataModelManagement` alone can no longer create, change or delete them, and
  no association to them is written for such a caller, whatever its role or origin (a pipeline's `Uses`, an adapter's
  `PipelineServiceAccount`, an AI agent's `UsesAiConfiguration`, ...): both ends of an edge are judged. Unlinking is
  judged like linking: the old target of a replaced to-one edge to one of these types is judged like a link, so an RT
  import that re-points such a role away from one of them is refused before the stored edge is deleted. Grant one of the
  two roles where such configurations are maintained. Details: `docs/data-permissions.md`.

### Added

- **AB#11302** - a blueprint update can save the values it overwrites before its first change (`System/BlueprintBackup`, no CK
  model change) and say whether it can be undone (`Reversibility`, one reason per cause). **Off by default**
  (`BlueprintUpdateOptions.Snapshot`): no backup is written and updates run as before; preview, dry run and result say "No
  backup, no way back" (`NoSnapshot`). Switch it on only when every service of the installation runs this engine, because an
  older one hands out the content of a backup. With `AllowWithout` an update whose backup cannot be saved or is larger than
  150 MB runs and says so; with `Required` it is refused (`BLUEPRINT_SNAPSHOT_FAILED`, `BLUEPRINT_SNAPSHOT_TOO_LARGE`). Switched
  on, a second update of the same blueprint and tenant while one runs is refused (`BLUEPRINT_UPDATE_RUNNING`).
  `ApplyBlueprintAsync` saves a backup only when `BlueprintApplyOptions.Snapshot` is set. New public API:
  `IBlueprintSnapshotStore`, `BlueprintSnapshot*`, `BlueprintReversibility`, `IBlueprintService.PreviewUpdateAsync` with
  `BlueprintUpdateOptions`. `BlueprintBackup.SnapshotJson` is withheld from every generic read path. Settings: section
  `BlueprintSnapshots`. See `docs/blueprints.md`, "Backup and Rollback".

- **AB#11302** - the backup of a blueprint update also reads the entities the tenant archived. The import writes over such a
  seed entity and makes it active again; the backup listed it as added, without its old values. It is now saved as changed,
  with its old values and `BlueprintSnapshotEntity.StateBefore` = `Archived` (new optional member, format version stays 1).
  The import now reads archived entities too when it keeps stored values (`ImportRtModelCommand`, blueprint-lock preflight):
  before, an upsert over an archived entity replaced its tenant-owned values, secrets and creation stamp with the seed's. Its
  runtime state (e.g. `DeploymentState`, the `Status` of a deleted archive, whose table is gone) still comes from the import; the
  backup saves the overwritten values. The blueprint lock is still checked only on entities that are not archived.
  The error of an update refused without a backup names the real option, `Snapshot = AllowWithout` (it said
  `AllowWithoutSnapshot`).

- **AB#11295** - per-type entries of the default reader rule: `DataPermissions:DefaultReaders:RolesByType:<Model/Type>`
  (`RtDefaultReadOptions.RolesByType`, `RtDefaultReadPolicy.RolesByType`/`AdmitsType`/`DefaultRolesByType`) admit further
  roles for exactly one type - not its derived types, never past a replacement set such as `System.Identity`. Keys use
  the writer rule's grammar (`Model/Type`, `Model_Type` in an environment variable, versions dropped); the map is merged
  onto the default. A key that is not `Model/Type` is not checked at start: the rule fails closed when it is first built
  (every read throws). Default: `System.Ai/KnowledgePage` and
  `System.Ai/KnowledgePageVersion` admit `KnowledgeLinter`, the role System.Ai.Knowledge gives its lint service account
  `knowledge-linter`, so the lint and the nightly platform-update adoption keep reading the knowledge pages in Enforce and
  read nothing else. No other reader changes.

- **AB#8902** - opt-in attribute selection for runtime queries: `RtEntityQueryOptions.SelectedAttributes` (an ordered
  `IList<string>`, `null` = every attribute, as before) and the builder `SelectAttributes(params IEnumerable<string>)`.
  With a selection the MongoDB runtime repository returns the entities with only the selected attributes plus those the
  query names itself (field filters, attribute search, sort orders, geospatial filters, aggregations); system fields and
  associations are always returned; a path selects its root attribute. Entities read with a selection are read models:
  a repository that left attributes out marks them, and `EntityUpdateInfo.CreateReplace`/`CreateInsert` (every replace
  and insert of the engine) refuse such an entity with a `RuntimeRepositoryException` before anything is written; a
  partial update (`CreateUpdate`) writes only the attributes it holds and stays allowed. Other repositories (`LocalDirectoryRuntimeRepository`) ignore the selection and read every
  attribute. Additive, no behaviour change without a selection.

- **AB#10896** - CK model changelogs take changelog fragments. `octo-ckc ValidateVersion` reads `changelog.d/AB<id>-<slug>.md`
  of the repository (format of the shared changelog collector: `### <section>`, `target: <model>/CHANGELOG.md`, text);
  with `--changelog` the fragments of the validated model go into the section of the declared version (under the heading
  of their section, in the collector's order) and are deleted. New findings: `OCTO-CK105` (invalid fragment, target
  missing or no CK model), `OCTO-CK106` (fragment for an already published version), `OCTO-CK108` (fragments wait uncollected for an
  unpublished version); both are warnings, errors with `--changelog` (CK106) or the new `--requireCollectedFragments`
  for the publishing run (consumer change: the CK publish template sets it after this release), `OCTO-CK107` (the section of the
  declared version exists while fragments wait, or holds lines the generator does not write, which a re-run would lose).
  Without fragments the changelog output is unchanged. New public API:
  `CkChangelogFragments`, `CkChangelogFragment`, and on `ICkChangelogGenerator` a `Generate` overload with fragments and
  `HasSection` and `GetUngeneratedLines` (an own implementation of the interface must add them). Docs: `docs/ck-semver-rules.md` ("Changelog
  fragments").

- **AB#10955** (security) - two optional caller keys on the `authorization` block of a CK v2 method, both `bool`, default
  `false`: `allowParentTenantAdministration` (an administrator of a parent tenant - user token of the parent, one of the
  declared roles - may call the method on a registered child tenant; the services enforce the hierarchy rule) and
  `anyTenantCaller` (every user of the tenant with `octo_api`, the declared scopes and a `sub` may call the method without
  a role). Compile rule message 104: `allowParentTenantAdministration` needs a non-empty `roles` list, `anyTenantCaller`
  excludes `roles`, the two keys exclude each other; message 90 in a `ckLanguage` 1 model. SemVer rows M20/M21
  (`false` -> `true` Minor + acknowledge, "security: method access widened"; `true` -> `false` Major). A model that sets
  either key carries `minEngineVersion` `CkEngineVersion.MethodCallerKeysMinEngineVersion` (`3.5.108`; raise it before
  merging when a release was cut in between). `CkMethodGraph.AllowParentTenantAdministration` / `AnyTenantCaller`; the
  docs generator marks such methods. Models that do not use the keys compile byte-identically. The model-language keys
  need a schema release before a catalog model uses them.

- **AB#6550** (security) - seed guards for blueprint operations. New host interface `IBlueprintSeedGuard`
  (`Runtime.Contracts/Blueprints`): `ApplyBlueprintAsync` asks every registered guard for the seed of the root and every
  imported dependency blueprint, `ApplyUpdateAsync` for the target seed, before anything is written; a refusal fails the
  operation with message 57, a failing guard or unreadable seed with message 56 (fail closed). New read-only
  `IBlueprintService.ReadSeedEntitiesAsync` returns the stamped seed of a blueprint version. `BlueprintService` takes the
  guards as an optional constructor argument; a host without a guard behaves as before. New
  `BlueprintSeedElementIds` (`Runtime.Contracts/Blueprints`): the one definition a seed guard and a later seed
  comparison use to recognise a CK type or attribute in a seed (versions ignored, attributes qualified or unqualified)
  and to find an attribute set twice; `ReadStrings` reads a string-array seed value the same way for both. A guard
  reports a finding that does not refuse the seed with `BlueprintSeedGuardContext.AddWarning`; the engine adds it to
  the install result (`OperationResult`) and the update result (`Warnings`) as message 58. New
  `BlueprintPlatformRoleNames`: the one list of platform role names a blueprint can never hand out (asset repository
  seed guard and communication controller). Docs: `docs/blueprints.md` ("Seed guards").

### Fixed

- **AB#11360** - a blueprint update on a tenant that never had stream data no longer fails with "No models satisfying
  'System.StreamData-...'" when the blueprint contains archives or depends on `System.StreamData`. It leaves the archives
  out like the install does and names each of them in `ArchiveActivations`, also when nothing else is left to import.
  Preview and dry run name them in a warning and no longer count them as additions. On a tenant whose stream data was
  switched off later, the archives of the seed no longer count as added or updated, and an unlocked one no longer raises a
  conflict, because the update does not write them. No change with stream data on.
- **AB#11340** - a blueprint update in mode `Full` no longer deletes entities of a derived type that the new seed still
  contains, nor entities the new seed renames or gives another type (data loss since r3.3.97). Dropped entities are deleted
  once and under their stored type, so their associations go with them. Seed and tenant are compared by one rule: the `rtId`
  within the collection, then the well-known name within exactly the stored type. **Behaviour change:** an unlocked entity
  the seed renames or gives another type raises `UserModified` in every mode instead of being overwritten, `Safe` no longer
  overwrites a locked one, and a tenant-owned entity the tenant deleted stays deleted when the seed renames it. Associations
  follow an entity to its new type, and keep the stored type when the import fails. A conflict found only after the CK models
  were updated is named in the result. An uninstall keeps a tenant-owned entity stored under another type than the seed
  names. Migration steps that name a target prefer the named type over derived types. The rule is the table "What an update
  does with each entity" in `docs/blueprints.md`.
- **AB#11250** - the minimum, maximum and average of a result aggregation over an empty set are `null`
  (`StatisticsResult.Value`, already nullable) instead of an `InvalidOperationException` ("Sequence contains no
  elements"); count and sum stay 0. One origin without targets no longer fails the nested aggregation of every other
  origin of the read. Sets with entities and groups are unchanged: a null or missing value still enters as 0.

- **AB#11227: write checks read the stored entity raw.** `IRuntimeRepository.GetRtEntityByRtIdAsync` applies the caller's
  read filter in the MongoDB repository (engine-mongodb), so the write guard's stored-entity cache
  (`DataPermissionWriteGuard`) and the archive definition guard of the generic entity API now read with
  `GetRawRtEntitiesByRtIdAsync`; a write the caller may make is still judged against the stored entity. The contract of
  `GetRtEntityByRtIdAsync` documents the filter. No change for system sessions.
- **Breaking (in Enforce): reading a type without an enforced data policy needs a reader role (AB#10501, AB#11221).**
  Such types were readable by every authenticated principal, a client without any tenant role included. The new
  default reader rule (`RtDefaultReadPolicy`, same shape as the default writer rule of AB#10093) admits a non-system
  caller only with a role of the type's reader set: `TenantManagement`, `Development`, `DataModelManagement`,
  `CommunicationManagement`, `TenantReader` for every type, plus `DashboardManagement`, `DashboardViewer`
  (`System.UI`), `BotManagement` (`System.Bot`) and `ReportingManagement`, `ReportingViewer` (`System.Reporting`),
  inherited along the base types; a role an AuditOnly data policy grants Read on the type admits too. The types of
  `System.Identity` (and types derived from them) have the replacement set `UserManagement`, `TenantManagement`: no
  other role and no AuditOnly grant reads them. Types with an enforced data policy (decided by the policy alone) and
  system sessions are unchanged. The rule is part of the read filter (`IDataSecurityFilterFactory`), so it covers every
  read path the filter serves (typed and generic queries, by id, counts, association targets, deep graph, interface
  queries, number-range reports, the read filter of updates and deletes); each row is judged by its stored type id, a
  row of a type unknown to the CK cache is denied to a caller outside the broad set. Mode per host in
  `DataPermissions:DefaultReaders:Mode`: `Off`, `AuditOnly` (default of this release: every row is returned, audit
  event `DataPermissions.DefaultReadViolation` with subject, principal kind, roles, type and path, aggregated per
  tenant, subject, type and path per window, 15 minutes by default; its log form names the client id, never the
  subject or a token) or `Enforce` (0 rows, no error). New public API: `RtDefaultReadPolicy`, `RtDefaultReadMode`,
  `RtDefaultReadOptions`, `RtDefaultReadScope`; `RtDataSecurityQueryFilter` gains `DefaultDeny`, `DefaultReadAudit`,
  `IsProtected`, `IsFullyReadable` and `IsAlwaysDenied` (the cache segment carries the default deny);
  `IDataPermissionResolver` gains `DefaultReadPolicy` (default `null` = the host's configured rule);
  `DataPermissionAudit.PublishDefaultReadViolationAsync`. **Ships with octo-construction-kit-engine-mongodb** (the
  renderer and the read paths use the new filter members); release both together. Details: `docs/data-permissions.md`,
  "Default reader rule". The read scope is cached per tenant, role set and whether a subject is set (an owned-only
  grant admits only a caller with a subject). **Not covered yet:** watch subscriptions (entity and association change
  streams) apply no read filter; closing them is part of the service wiring (AB#11219 S2) and a precondition for
  `Enforce` on any cluster.
- **AB#11123** - `ApplyBlueprintAsync` merges the `ckModelDependencies` of the root and its blueprint dependencies
  into the intersection of their ranges per CK model (highest floor, lowest ceiling), independent of the install order.
  Before, the first declaration in the install order won (`GroupBy(Name).First()`), so a dependency's lower floor hid
  the root's higher one: installing EnergyCommunity.EdaIntegration 3.4.x (`Basic.Energy-[2.2,3.0)`) after
  EnergyCommunity.Base 3.9.0 (`Basic.Energy-[2.0,3.0)`) left Basic.Energy at 2.0.0 and failed in the seed import with
  `No models satisfying 'Basic.Energy-[2.2,3.0)'`. The model is now lifted to the highest floor. Ranges of one model
  that do not overlap fail the apply before anything is installed (error 76, naming the model and each range with its
  blueprint). Docs: `docs/blueprints.md` ("Several blueprints declaring the same model").
- **AB#10866** - an archive delete (`DeleteStrategies.Archive`, the default) archives the entity and removes its
  associations; `Erase` removes both. This has been the behaviour for the associations the graph rule engine reads
  before the write since 2023 and is now the documented contract (`docs/runtime-semantics.md`, section "Delete is
  Archive by default"). `BulkRtMutation` no longer sets the associations of an archived entity to `RtState.Archived`;
  instead, after removing the collected associations, it removes every association still stored with a deleted entity
  as origin or target (both strategies, active or archived). Behaviour changes: an association another writer stores
  after the rule engine's read and before the delete (session without a transaction) was archived by an archive delete
  and kept by an erase; it is now removed in both cases, so no active association points at a deleted entity. An
  archived association of the deleted entity (written by an import of an archived entity, or by an older version) was
  kept and is now removed too. In a MongoDB
  transaction both reads see the transaction's snapshot; an association committed by another writer after that
  snapshot stays, as before. No stored-data change, no migration. Tests for both strategies:
  `ArchiveDeleteAssociationsTests` (local directory repository here, including an association written after the rule
  engine's read; MongoDB in engine-mongodb).
- **AB#10775** — the local directory data source (`LocalRepositoryDataSource`, used by the engine's system tests) reads
  associations by origin/target/role pair like the MongoDB data source: with archived records included the pair
  filters still apply (before, an operator-precedence error matched every record), and every stored copy of a requested
  pair is returned once instead of only the first one. Archived records stay excluded unless the global filter includes
  them; the MongoDB data source keeps returning them always (unchanged, now documented on both). No public API, CK model
  or schema change.
- **AB#1573** — the CK compiler reads model source files with the extension `.yml` exactly like `.yaml`. The folders
  `types/`, `records/`, `enums/`, `attributes/`, `associations/` and `interfaces/` take both, a file is read in ordinal
  order of its path, and the `CkLintRuntimeStateMarkers` lint and the incremental-build input globs of `CkCompile` see
  `.yml` files too. The same element in both `x.yaml` and `x.yml` gets no new rule (the existing duplicate handling
  applies). Before this fix a `.yml` file was ignored silently. Migration scripts keep their explicit `scriptPath` and
  the compiled output stays `.yaml`.
- **AB#9710** — republishing a CK model to the local file-system catalog on Windows no longer fails with "Access to the
  path is denied" while the model is being read. `LocalFileSystemCatalog` reads the model file and its index files
  into memory and closes them before parsing (`CatalogFileIo.ReadSharedAsync`, new sync twin
  `CatalogFileIo.ReadAllTextShared`), as the catalog-cache readers already do, so its own readers never hold a file a
  publish renames over. A publish retries the rename and the index updates with a growing delay for up to 30 s
  (`CatalogFileIo.RetryTransientAsync`, shared with the cache writer) instead of 20 x 100 ms, so a file another process
  holds for a few seconds no longer fails it; after the budget it fails with an `IOException` that names the file and
  the number of attempts. Other errors of the move are no longer retried.
- **AB#10652** — a record in a YAML runtime model (blueprint seed) may have list and record members. `RtYamlSerializer`
  read a record member only as a scalar, so a StringArray member (for example `System/NumberRangeRelease.ReleasedValues`
  in `System/AutoIncrement.Release`), a nested record or a RecordArray member failed the seed with
  `Expected 'Scalar', got 'SequenceStart'` (or `'MappingStart'`). A list member is now read as a list, a record member as
  a record, at any depth, as on the top level of an entity; a scalar member is still read as its string. A member is null
  only in the writer's own null form: no `value` key (the writer leaves it out for a null) or an empty plain value
  (`value:` with nothing). Every other scalar stays text, also `null`, `~`, `Null` and `NULL`, because the writer emits
  these words unquoted for a String value; an empty text is written as `''` and stays text. Before, a member without
  `value` failed the read, so a null `Record` or `RecordArray` member could not be read back. Writing already produced these shapes and now round-trips.
  **Behaviour change:** the RT import refuses a list or a record given for a `String` attribute, on an entity and in a
  record (`ExchangeException`: "attribute '<name>' of type '<entity type>' is a String, but the value is a list or a
  record", a record member names its entity's type; nothing is written). Before, such a value was stored as its .NET type name
  (``System.Collections.Generic.List`1[System.Object]``); every other scalar type already failed. A seed that relied on
  that now fails the import. None of the 487 seed files in the local monorepo checkouts (2026-12-07) gives a `String`
  attribute a list or a record. A System.Text.Json array or object (`JsonElement`, as blueprint migration steps pass
  values) counts as a list or a record too; before, it was stored as JSON text. The import also refuses a `StringArray`
  attribute with a list or a record as an element ("is a StringArray, but an element is a list or a record"); before,
  that element was stored as its .NET type name or JSON text. A `RecordArray` attribute or record member with an
  element that is not a record (`value: [a, b]`) is refused too ("is a RecordArray, but the value is not a list of records",
  nothing written); before, it failed with an `InvalidCastException`. Also refused, nothing written: a value for a
  `Record` that is not a record (a list or a scalar) or a record without `ckRecordId` ("is a Record, but the value is
  not a readable record"), and a single record or a text (also an empty one) for a `RecordArray` instead of a list.
  Before, the wrong `Record` value was dropped, a single record or an empty text stored the `RecordArray` as an empty
  list (on an upsert over the stored records), and a record without `ckRecordId` failed with a `NullReferenceException`.
  A blueprint migration Add step (System.Text.Json, every value a `JsonElement`) now stores a `Record` attribute given
  as a JSON object with `ckRecordId` and a `RecordArray` given as a JSON array of such objects, nested members included;
  before, both were dropped without an error (the record was missing, the array stored empty). A JSON object without a
  readable `ckRecordId` (missing, empty or not a string) for a `Record` ("is a Record, but the value is not a readable
  record") and an array element
  that is not such an object for a `RecordArray` are refused, nothing written. A migration **Update** step follows the
  same rule for `String` attributes: a JSON object or array for a `String` attribute fails the step before any entity
  is replaced ("Migration update rejected: … is a String, but the value is a list or a record"); before, it was stored
  as raw JSON text.
  **Meshmakers.Octo.Runtime.Contracts:** `RtRecordTcDto.CkRecordId` carried the System.Text.Json converter for type ids
  (`RtCkIdTypeIdConverter`), so every System.Text.Json serialization or deserialization of an `RtRecordTcDto` threw
  `InvalidOperationException`. It now carries `RtCkIdRecordIdConverter`; consumers get the fix with the next package
  version. The public API is unchanged.

- **AB#10603** (AB#10655) — the item form of the association records of several origins pages per origin in the data
  source. `IRuntimeRepository.GetRtAssociationsAsync(session, rtEntityIds, options)` with `Take > 0` asks the data source
  for at most `Skip + Take` records per origin and the total per origin, and pages over those; before, every matching
  record of every origin was loaded and the page was cut in memory (`associations { definitions(first: N) }` over a parent
  with many records loaded all of them). For `GraphDirections.Any` the inbound records come first, as before, and the
  outbound limit of an origin is what its inbound records left of `Skip + Take`. Items, order and totals are unchanged, and
  so are the form without `Take` (every record) and with `Take = 0` (count only). New protected virtual
  `RepositoryDataSource.GetRtAssociationParentPagesAsync` (with `RtAssociationParentKey`, `RtAssociationParentPage`): the
  base implementation enumerates the matching records as before; `octo-construction-kit-engine-mongodb` overrides it with
  one aggregate per CK type and direction that holds at most n records per origin (n = the largest limit of the call's
  origins, at most `Skip + Take`; an origin with a smaller limit is cut to it when the result is read). Docs:
  `docs/runtime-semantics.md` ("Association records of several origins").

- **AB#10636** (security) — the engine's default audit sink never writes the `sub` into a service log line.
  `AuditEvent.LogMessage` (new, additive) is the form of an event for a service log: every publisher whose `Message`
  names a subject sets it and names the caller by its client id (`RtLoggableCaller.ClientName`, `none` when unknown) -
  the data-permission read, write and default-writer violations (`DataPermissionAudit`, new optional `clientId`
  parameter), the blueprint-lock violations of the write funnel, the permission evaluator and the RT import, and the
  import's stripped-blueprint-attributes event. `LoggingAuditEventSink` writes `LogMessage`; an event without one is
  written with the subject of its `SubjectId` metadata replaced by `<subject withheld>`. Aggregated summaries carry
  both forms. The event repository (common-services) keeps `Message` with the subject: the tenant's audit trail is
  unchanged; the metadata gains `ClientId`. **Metric change:** `octo.datapermissions.audit.violations` carries the tag
  `client_id` instead of `subject` (same sanitizing, `none` when unknown) - dashboards or alerts on `subject` must
  switch. The RT import's data-policy write violations carry the caller's client id too (the import security
  context now sets it), not `none`. Docs: `docs/audit-trail.md`, `docs/data-permissions.md`.

- **AB#8793** (AB#10389) — the association records of several origins have a count-only form.
  `IRuntimeRepository.GetRtAssociationsAsync(session, rtEntityIds, options)` with `Take = 0` counts the records of
  every origin on the server (grouped by origin, inbound and outbound summed for `GraphDirections.Any`) and loads none;
  each origin's result set has the total of the item path and no item. Before, every matching record of every origin
  was loaded and the page was cut in memory. Used by the asset repository's `associations { definitions(…) }` for a
  `totalCount` / `pageInfo` selection. The item form (any other `Take`) is unchanged and still pages in memory.

- **AB#10592** (security) — write-guard log lines name the client in every service, never the `sub`. New
  `RtLoggableCaller` (`Runtime.Contracts`): the one rule for caller names in log lines (`ClientIdFrom(ClaimsPrincipal)`,
  `ClientIdOrNull`, `ClientName`, `Name`, `Roles`; allow-list ASCII letters, digits and `. _ - : @ /`, at most 128 characters, at most
  20 role names), moved here from the asset repository so every service shares it. `RtSecurityContext.WithClientId`
  and the new `RtImportCallerContext.ClientId` / `WithClientId` (additive; null names the client `none`). The default
  writer rule's line now renders role names and the write channel through the same rule (Tyr's finding on #416: they
  went in unsanitized, and the old `Sanitize` kept U+2028/U+2029 and bidi characters), and the RT import's lines name
  the client the producer passed instead of `none`. The import's refusal lines (blueprint lock, data permissions,
  generic create, stored type, identity edges, `writeAccess`) name `client '<id>'` instead of `subject '<sub>'`; audit
  events keep the subject. Docs: `docs/data-permissions.md` (also: the example line named `HelmRepositoryConfiguration-1`,
  the live line has no `-1`).

- **Security: System 2.11.0 closes the platform registries to caller writes (AB#10583).** `System/Tenant`,
  `BlueprintInstallation`, `BlueprintHistory`, `BlueprintBackup` and `MigrationHistory` declare
  `writeAccess: { channels: [ System/PlatformRegistry ] }`, a channel no service sets: only system sessions write them,
  every caller-scoped write (GraphQL mutations, the caller path of `ImportRt`, adapter write nodes) is refused with
  message 144. Before, a tenant owner could write `System/Tenant` rows into its own registry, which the MongoDB engine
  followed when it resolved a child tenant. `Configuration`, `TenantConfiguration`, `TenantModeConfiguration` and
  `AutoIncrement` stay writable (users edit them). Minor + acknowledge (row T8); the model's `minEngineVersion` is the
  writeAccess minimum 3.5.71 (was 3.5.1), and so is the compiled `minEngineVersion` of every model built against it (publish equivalence:
  compiler-stamped metadata, no version bump of dependents). Details: `docs/system-ck-models.md`, "Platform registries".

- **Security: the default writer rule logs its Enforce refusals (AB#10584).** In Enforce the rule refused a write
  (message 178 or 179) and counted it, but wrote no service log line; only AuditOnly logged. Both modes now write one
  warning per type, operation and mode of a write call, on every write path including the RT import:
  `Default writer rule (Enforce, refused)` or `(AuditOnly, not blocked)`, with client id, principal kind, the caller's
  roles, operation, type, tenant, path, channel and writer set. The AuditOnly line no longer names the subject: it
  names the client id from the new `RtSecurityContext.ClientId` (the token's `client_id`, set by the service; `none`
  when unset), never the subject, which is a user's `sub` also for delegated tokens of principal kind Client. So no
  line contains a user's `sub`, a token, an entity id or attribute values (the audit event in the tenant keeps the
  subject). An AuditOnly violation of a change set an Enforce violation refused is logged as `(AuditOnly, change set
  refused)`. Details: `docs/data-permissions.md`, "Service log line (both modes)".

- **Security: per-type replacement writer sets in the default writer rule (AB#10487).** `RtDefaultWritePolicy` takes
  `RolesByType` (`DataPermissions:DefaultWriters:RolesByType:<Model/Type>`): a type listed there, and every type derived
  from it, is written only by a role of that set, whatever the broad set, the model roles or a data-policy grant say;
  an entry of a derived type can only narrow its base type's set. Default: `System.Communication` DeployableWorkload,
  DeploymentSite, HelmRepositoryConfiguration and ServiceAccountConfiguration need `CommunicationManagement` or
  `TenantManagement`, so a `DataModelManagement` or `Development` holder no longer writes workloads through ImportRt,
  MCP or pipelines either (before: only the asset repository's GraphQL guard narrowed it). Staged with its own mode
  `TypeRolesMode` (default `AuditOnly`: no write changes until a cluster sets `Enforce`), and per entry with
  `TypeRolesModeByType:<Model/Type>` (a host arms one entry without the others). A configured `RolesByType` map is
  merged onto the default entries (a default entry is never dropped by omission or a misspelt type name), and a key that
  is not `Model/Type` makes the rule refuse to start; a base-type write is judged on every derived type, strictest first. New message 179 and the
  decision counter `octo.datapermissions.default_write.decisions` (labels `outcome`, `writer_set`, `operation`, `path`,
  `principal_kind`). Details: `docs/data-permissions.md`, "Replacement writer sets per type".

- **Compiled CK output is LF on every platform (AB#10363).** The compiled model YAML (`ck-*.yaml`, YamlDotNet
  `WithNewLine("\n")`), the catalog JSON (`ck-*-<version>.json`, `CkJsonSerializer`) and the index files of the local
  and GitHub CK model catalogs (`JsonSerializerOptions.NewLine = "\n"`) were written with `Environment.NewLine`, so a model
  compiled on Windows had CRLF and differed byte for byte from the Linux-built release; the CK cache JSON is written
  without indentation and had no line breaks before either. Linux-built (released) models are byte-identical before
  and after (the golden tests `CkV1CompileOutputUnchangedTests` prove it), no CK model change, no catalog format change.
  Nothing compares stored catalog or cache files by bytes or hash across runs (the publish equivalence compares
  re-serialised models in memory, the GitHub catalog state token hashes the remote index it reads twice in one
  publish), so Windows-built local catalogs need no forced republish: their CRLF files are read as before. A publish
  of a new version writes its model file and the model-version index with LF; the root and library indexes are
  rewritten only when a publish adds a new model or a new major version, and the files of other versions stay as they
  are. Blueprint catalogs are not changed. The repository gets a `.gitattributes` (`* text=auto eol=lf`, binary
  exceptions): test sources, sample data and golden files are LF in every checkout whatever `core.autocrlf` says, so
  `ConstructionKit.Compiler.Tests` is green on Windows. An existing Windows checkout keeps its CRLF files until they
  are checked out again (new lane worktrees are LF).

- **Security: the stored-type invariant closes its remaining gaps (AB#10499, after AB#10489).** In the write funnel a
  **replace** now needs the stored record to be of exactly the named type (before: any type derived from it), so naming
  a concrete base no longer turns an entity of a stricter derived type into a base record; an **insert written in bulk
  mode** (it replaces an archived record, or any record with `Upsert`) is judged the same way. A plain insert is
  unchanged: the persistence refuses a stored rtId with its duplicate-key error. **Behaviour change** for the caller
  path of the RT import: an association edge whose target is stored as another type is dropped like an edge to a
  missing target (same audit event and skipped list) instead of failing the import, so the answer no longer tells
  whether the rtId exists (decided by Odin, option A). The graph validation now counts the association ends it answers
  like missing ones in `octo.datapermissions.stored_type.refusals` (new `path` label value `graph_validation`). Tests
  cover the default writer rule through a concrete base whose derived type has another writer set, and the bounded
  upsert oracle of the JSON import. Details: `docs/data-permissions.md`, "Stored-type invariant".

- **Security: stored client and API resource secret values are withheld from every generic read path (AB#10520).**
  New `WithheldAttributeValues` (ConstructionKit.Contracts) lists `System.Identity/Value`, the member `Value` of the
  identity records `Secret` (`Client.Secrets[].Value`, `ApiResource.Secrets[].Value`: unsalted SHA-256 hashes) and
  `UserToken`. `CkTypeAttributeGraph.IsReadableOutsideMethod` and the new `IsExposedInOutput` are `false` for it, so the
  consumers that ask the graph treat it like a Hidden attribute when they read: the default query columns, the RT
  export (`RtEntityToTcDtoConverter`), the archive column guard (`ArchiveHiddenColumnGuard`), the SDK DTO mapper, the
  mesh adapter and, with their own changes, the asset repository GraphQL and the MCP server. Writes are unchanged: the
  declared `Access` stays ReadWrite, seeds, imports and the identity CK methods still store the value, and the identity
  service reads it through its system stores to authenticate clients. No CK model change; temporary until the next
  System.Identity major makes the assignments `access: Hidden`. Callers that use the static
  `AttributeAccess.IsReadableOutsideMethod(access)` do not see the list: ask the graph instead. A consumer with a by-name
  fallback (a set of hidden attribute names for unknown types or navigation paths) must not add the withheld names to it
  (`Value` is a common name; report services needed this fix): match the pair `container.member` (`ClientSecrets.Value`)
  as the asset repository, the MCP server and the report services do. `ArchiveHiddenColumnGuard` now strips every index
  of a path segment (`[0]`, not only `[*]`).
- **Security: a write never reaches an entity stored as another type (AB#10489).** Types share the collection of
  their collection root (every configuration type under `System/Configuration`), and the persistence writes by id, so a
  non-system caller on a tenant without data-policy rules could name an unguarded sibling type (e.g.
  `MqttConfiguration`) and update, replace, delete or associate an entity of a guarded type (`AiToolPolicy`,
  `Mandate`, `Agent`) past `writeAccess` and the default writer rule, which judge the named type. The stored-type step
  of the write funnel now runs for every non-system caller, with or without policies, and judges both ends of an
  association change (before: the origin only), also an end the same change set inserts. The bulk import paths and the
  caller path of the RT import (YAML before the first write, JSON per bulk) run it too. It fails closed: a named type
  the CK cache does not know, a stored record without `ckTypeId` where the record is read (a shared collection, or a
  create or upsert of a type with derived types), and a bulk or RT-import entity or edge target that names no CK type
  are refused. An update, replace, delete or association change refused this way is answered exactly like a write of a
  missing entity. An upsert cannot be (a missing rtId is created), so its refusal tells a caller who may write the
  named type that an rtId it holds exists under another type (known limitation, no content, no write). Every refusal
  is counted in `octo.datapermissions.stored_type.refusals` (labels `path`, `reason`). A create or upsert (bulk import,
  RT import) names the exact type it writes, so an existing entity must be stored as exactly that type: **behaviour
  change** for caller imports - an upsert under a base type of the stored entity, and an upsert over a stored entity
  without a `ckTypeId` where it is read, are refused now (they used to replace it, also past a stricter derived type,
  and rewrote the stored type to the base). Only caller paths are affected (the user RT import through the bot job,
  non-system bulk imports); blueprint seeds, restore and migrations run on the system path. Exports write the stored
  type and refuse a record without one, and every read filters by type, so no export or re-import names a base type or
  meets such a record. Cost: one raw read per named type and change set, for types that share their collection with
  types outside their subtree and for creates and upserts of types with derived types. **Ships with
  octo-construction-kit-engine-mongodb PR 304** (filter writes carry the type of the named subtree); release both
  together. Details: `docs/data-permissions.md`, "Stored-type invariant".

- **Breaking (in Enforce): writing a type without an enforced data policy needs a writer role (AB#10093).** Such types
  were open to every authenticated principal, a client without any tenant role included, also where a `writeAccess`
  block admits a principal kind (`[Interactive, Client]` on System.Communication workloads). The
  new default writer rule admits a non-system caller only with a role of the type's writer set: `TenantManagement`,
  `Development`, `DataModelManagement`, `CommunicationManagement` for every type, plus `DashboardManagement`
  (`System.UI`), `BotManagement` (`System.Bot`) and `ReportingManagement` (`System.Reporting`), inherited along the
  base types; a role an AuditOnly data policy grants admits too. Types with an enforced data policy, writes on a
  channel every `writeAccess` block lists, and system sessions are unchanged; a caller `writeAccess` admits only by
  its principal kind needs a writer role too. It runs on the write funnel, filter
  writes, bulk imports and the user path of the RT import; message 178 `RtDefaultWriteDenied` (`operation`, `rtId`,
  `ckTypeId`, `writerRoles`, `principalKind`, `roles`). Mode per host in `DataPermissions:DefaultWriters:Mode`:
  `Off`, `AuditOnly` (default of this release: the write passes, audit event `DataPermissions.DefaultWriteViolation`
  with subject, principal kind, roles, type, operation and path, plus one warning per type and operation of each write call in the service
  log, the cluster-wide survey) or `Enforce`. `IDataPermissionResolver` gains
  `DefaultWritePolicy` (default `null` = AuditOnly); a wrapping resolver must pass it through. Details:
  `docs/data-permissions.md`, "Default writer rule".
- **A pipeline started inside a suppressed read scope stays suppressed (AB#9937).** `RuntimeReadScope.BeginExecution`
  inherits the suppression of a surrounding `RuntimeReadScope.Suppress()`, as `BeginNode` already did, so the reads of a
  pipeline that deliberate batch work (a migration, an import) starts are not reported as unbounded; outside a
  suppression nothing changes. Documented on both methods, pinned by
  `RuntimeReadScopeTests.BeginExecution_InsideSuppress_InheritsTheSuppression_UntilTheSuppressionEnds`. The assertion
  in `DataPermissionResolverRuntimeReadScopeTests` that could not fail is dropped; the guard tests of
  octo-construction-kit-engine-mongodb prove it instead.
- **Message numbers for empty CK model drafts (AB#10365).** The asset repository's draft check (`Models/ValidateCk`,
  and `Models/ImportCk` with a source draft) now refuses a source draft that compiles to no type, record, enum or
  interface, and a draft file the compiler does not read. The catalog reserves the numbers: 176
  `CkModelDraftDeclaresNoElements` (`modelId`, `detail`) and 177 `CkModelDraftFileNotRead` (`file`, `detail`), both
  errors. The compiler itself is unchanged: `octo-ckc Compile` still accepts such a folder.
- **A blueprint never drops an identity edge silently (AB#10244).** A seed or update diff whose edge of an identity
  association role (`AssignedRole`, `GroupMember`, `ChildGroup`, `MayActAs`, `GrantsPermission`) points at an entity that
  exists neither in the seed nor in the tenant used to install with the edge dropped (a client without its roles, only a
  warning in the log). `BlueprintIdentityEdgeGuard` now refuses the apply before anything is written, with the new message
  175 `BlueprintSeedIdentityEdgeTargetMissing` naming role, origin and target (`OCTO-CK175: ...` in an update result).
  Other edges with a missing end are still deferred (AB#9651). Today's blueprints point only at roles of
  `System.Identity.Bootstrap` (System.Ai.Builder, MeshmakersAccounting), which every set-up tenant holds. Covered by
  `BlueprintIdentityEdgeGuardTests`.

- **A delete of an association removes every stored copy (AB#10148, security).** An association (origin, role, target)
  stored more than once - written before the store enforced uniqueness - lost only one copy on
  `ApplyChanges(... AssociationModOptionsDto.Delete)`, so the remaining copy kept a revoked role or data permission
  effective. `GraphRuleEngine` now deletes every stored document of the association. A create of an association stored
  twice answers `AssociationAlreadyExists` instead of an `ArgumentException` from a duplicate dictionary key, and a
  batch that names the same create or delete twice applies it once. Deleting every copy of a mandatory to-one
  association is refused like deleting a single stored one (cardinality violation on delete). The check fails closed when the read of the stored edges comes back empty. No interface, CK model or data change; the unique
  index and the deduplication of existing duplicates are in `octo-construction-kit-engine-mongodb`. Covered by
  `GraphRuleEngineTests` (region "Duplicated Association Tests") and engine-mongodb `AssociationDuplicateTests`.

### Added

- **Records with several owners: StringArray owner attributes (AB#9436).** `ownerAttributePath` may now end in a
  StringArray attribute (an owner set); an owned-only grant reaches the record when the caller is in the list. New public
  predicate `RtDataOwnership` (`Runtime.Contracts.DataPermissions`: `IsOwnedBy`, `ToOwnerSet`) and
  `RtDataPermissionCkTypeHelper.GetOwnerAttributeKind` (`RtOwnerAttributeKind`: `CreatedBy`, `Single`, `Set`,
  `Unresolved`); `CkOwnerAttributePath` (`ConstructionKit.Contracts`) resolves the terminal attribute. The declared
  terminal decides the shape (a String owner is a string, an owner set is a list), and a declared path that does not
  resolve owns nothing and refuses owner-scoped writes of the owner attribute (never the single-owner rule). Under an owned-only Write grant the list cannot be changed (message 10106): an insert
  lists exactly the caller, an update or replace keeps the stored set; the caller RT import applies the same rule. A
  model that declares such an owner path carries `minEngineVersion` 3.5.90 (`CkEngineVersion.MultiValuedOwnerMinEngineVersion`,
  raise before merging when a release was cut in between). String owner attributes are unchanged. The list is
  maintained by CK method handlers with service rights; the engine does not derive it from associations. Docs:
  `docs/data-permissions.md` "Owner sets". Tests: `OwnedOnlyOwnerSetTests`, `ImportRtModelCommandDataPolicyTests`,
  `InheritanceResolverOwnerAttributeTests`.

- **Stable error codes of the released-document refusals (AB#9760).** `ReleasedDocumentLockedException.ErrorCode`
  `RELEASED_DOCUMENT_LOCKED` (with `MessageNumber` 168), `StornoRefusedException.ErrorCode` `STORNO_REFUSED` (messages
  169 to 172) and `DocumentAuditEntryAppendOnlyException.ErrorCode` `DOCUMENT_AUDIT_ENTRY_APPEND_ONLY` (with
  `MessageNumber` 173) are the one source of the code every API answers (asset repository GraphQL, mesh adapter
  pipeline nodes). The exception message now starts with the code (`RELEASED_DOCUMENT_LOCKED: Released documents ...`),
  so a caller that only sees the message - the job status of an asynchronous RT import - sees the code too. Tests:
  `LockRefusalErrorCodeTests`.
- **Document audit trail (AB#9762).** The engine writes the `System/DocumentAuditEntry` entries of a document itself:
  `Storno` - one entry on the original and one on the storno, `ReferenceRtId` crosswise - after the writes of a
  `BulkRtMutation` batch that releases a storno, in the session (and transaction) of the batch; the `Release` entry
  comes from the number modifier of engine-mongodb. Entries carry the caller's subject (a client's id for a
  client-credentials caller, none for a system session) and the UTC time; `Denied` entries no longer put the session's
  write channel into `Source` (the engine does not know the API path, so `Source` stays empty). Entries are append-only
  and only the engine creates them (design note D9): the write funnel and the bulk import refuse every insert, update,
  replace, delete and archive of an entry and an import of a new or changed one with the new
  `DocumentAuditEntryAppendOnlyException` (`Runtime.Contracts.Repositories`, message 173), whatever the options and the
  identity, system sessions included; an import of the stored content is a no-op. Consequence: `importrt` does not
  carry audit entries into another tenant; a tenant restore (mongorestore and attach) does. Tests:
  `DocumentAuditEntryLockTests`, `DocumentAuditTrailTests`, `StornoRulesTests`, `ReleasedDocumentDeniedAuditTests`.
- **Storno rules (AB#9761).** A storno is a document with an outbound `System/Cancels` association to the original it
  cancels; the original is not written and stays locked. The write funnel and the association import refuse a batch
  with the new `StornoRefusedException` (`Runtime.Contracts.Repositories`) when a `Cancels` association is created to
  a document that is not released (message 169, design note D7), to a storno (171), or from a type that is neither
  the type the original's range configures in `Release.StornoCkTypeId` nor derived from it (172), and when an original would have a second released
  storno (170, D6; a second storno may exist as a draft, its release is refused). `NumberRangeRelease` exposes
  `StornoCkTypeId`. The RT import passes the refusal on unwrapped. Tests: `StornoRulesTests`.
- **Released documents are locked (AB#9759).** A document whose stored state is one of the `ReleasedValues` of its
  number range (`System/AutoIncrement.Release`, design note D8) can no longer be changed or deleted by any write path:
  `BulkRtMutation` (every insert, update, replace, delete, archive and association change by id, by filter and in
  `ApplyChanges`, whatever the options and the identity, System sessions included) and the bulk import
  (`BulkInsertRtEntitiesAsync`: `importrt`, blueprint seed install and re-apply; `BulkRtAssociationsAsync`,
  `DeleteRtAssociationsByIdAsync`) refuse the whole batch with the new `ReleasedDocumentLockedException`
  (`Runtime.Contracts.Repositories`, engine message 168 `RtReleasedDocumentLocked`; the RT import passes it on
  unwrapped) and write one `System/DocumentAuditEntry` with `Action = Denied` per refused document outside the
  transaction. Only the range's `ChangeableAttributes` may change (never the number; the state only to another released
  value); an attribute written with its stored value is no change; outbound associations are locked, inbound ones are
  not. An import that carries the stored content is a no-op (not written); an import of a document the tenant does not
  hold yet keeps the number of the file. Once a range has handed out its first number its release configuration is
  locked too (design note D11): removing `Release`, changing `StateAttribute` or `StornoCkTypeId`, removing a released
  value, adding a changeable attribute and deleting the range are refused the same way (`NumberRangeReleaseLock`);
  adding a released value and removing a changeable attribute stay allowed. Drafts and ranges without `Release` behave
  as before. Behaviour change for
  callers that edited released documents: such writes now fail with message 168. Tests: `ReleasedDocumentLockTests`,
  `ReleasedDocumentImportLockTests`, `ReleasedDocumentDeniedAuditTests`, `RtAttributeValueEqualityTests`.
- **Partial updates can be modified before they are written (AB#9758).** New hook
  `IPreDocumentUpdateModification<RtEntity>` (`Runtime.Contracts.Repositories`, method `ModifyUpdatesAsync`):
  `BulkRtMutation` hands it the partial entities of a batch's updates (with `RtId` and `CkTypeId`) after the
  `IPreDocumentUpdateValidation` hooks and before the write; attributes it sets on them are written in the same update
  statement. `IPreDocumentModification` (insert and replace) is unchanged. `BulkRtMutation` takes the hooks as a new
  optional constructor parameter; skipped, like the other modifications, when `DisablePreDocumentModifications` is set;
  without a registered implementation nothing changes. engine-mongodb uses it to number a document when an update
  releases it. Implementers of the engine interfaces: nothing to change. Tests: `BulkRtMutationUpdateModificationTests`.
- **`NumberRangeRelease` reads the release configuration of a number range (AB#9758).** `Runtime.Contracts.Repositories`:
  `TryCreate` reads `System/AutoIncrement.Release` (null when absent, an error when `StateAttribute` or `ReleasedValues`
  is missing) and `IsReleased` tells whether a state value is in `ReleasedValues` (an enum value by the name of its CK
  enum value, a string as it is, case-sensitive) - the one rule of design note D8 for the numbering on release and the
  lock of released documents. Tests: `NumberRangeReleaseTests`.
- **Runtime reads can name their caller (AB#9824).** New ambient scope `RuntimeReadScope`
  (`Runtime.Contracts.Repositories`, `AsyncLocal`): `BeginExecution(RuntimeReadExecution)` describes one execution
  (tenant, pipeline, data flow, execution id), `BeginNode(nodeType, nodePath)` the node inside it, `Suppress()` marks
  deliberate whole-type reads (migrations, exports). The ETL runtime of `octo-communication-sdk` opens the scopes; a
  repository reads `RuntimeReadScope.Current` to report unbounded reads once per execution and node
  (`RuntimeReadExecution.TryMarkReported`). Additive: no interface or read method changes, no read changes its result;
  without a scope `Current` is null. The data-policy table load (`DataPermissionResolver`) runs suppressed, so a
  node's report names the node's own read, not the engine-internal policy read. Tests: `RuntimeReadScopeTests`,
  `DataPermissionResolverRuntimeReadScopeTests`.
- **Partial updates can be validated before they are written (AB#9755).** New hook
  `IPreDocumentUpdateValidation<RtEntity>` (`Runtime.Contracts.Repositories`): `BulkRtMutation` hands it the partial
  entities of a batch's updates (with `RtId` and `CkTypeId`) before anything of the batch is written - deletes, inserts
  and replaces included - so an implementation that throws refuses the whole batch. The pre-document modifications run
  on insert and replace only; this closes the gap for rules a stored entity must keep (engine-mongodb uses it for the
  number-range rules). Skipped, like the modifications, when `DisablePreDocumentModifications` is set; without a
  registered implementation nothing changes. Tests: `BulkRtMutationUpdateValidationTests`.
- **One blueprint draft validator for octo-bpm, the asset repository, the install path and MCP (AB#9371).**
  `IBlueprintDraftValidator` (`BlueprintCatalogs/`) checks manifest, seed data, the Secret seed lint and the CK model
  dependencies incl. their version ranges against the CK model catalogs; file sources for a directory, a zip/inline files
  and a catalog blueprint. Findings carry stable catalog codes 149-167 (`BlueprintDraftValidationCodes`); the texts of the
  former octo-bpm messages are unchanged, the Secret lint moves from the ad-hoc numbers 10/11 to 160/161.
  `octo-bpm validate|pack|publish` print each finding with its code and take `--ck-catalogs all|<names>` (default off,
  offline). `IBlueprintService.ValidateBlueprintAsync` delegates to the validator (the empty CK dependency check is gone).
  `ApplyBlueprintAsync` runs it before anything is installed and refuses only on findings that make the install fail
  anyway (149, 150, 151, 153, 155, 162, 164); every other finding is a warning in the install result. A dependency entry
  that starts with the version (`-[1.0,2.0)`) counts as nameless (162), not as a model of that name. Regression: of 557
  catalog blueprint versions (public and private) 554 have no blocking finding; the 3 others (private
  MeshmakersAccounting 3.10.0, 3.15.0, MeshmakersAccounting.Tesla 3.1.15) miss declared seed files and fail today already.
  A draft with an error still ends `octo-bpm publish` with a non-zero exit code (exit code -100, nothing published).

### Fixed

- **A failed archive activation logs no archive id at Warning or above (AB#9350).** When the CrateDB table provisioning
  of an archive fails (activate, retry activation, column reconciliation of an activated archive), and when recording
  the `Failed` status afterwards fails too, `ArchiveLifecycleService` now writes an Error line with the previous status
  and the exception type only; the archive id and the exception (whose CrateDB message may name the table) go to a
  Debug line. Behaviour is unchanged: `ArchiveActivationFailedException` is thrown and the archive goes to `Failed` with
  its status reason. Operators who searched Dash0 for the id at ERROR level find it in the status reason, the audit
  event, the trace (`archive.activate`) or at Debug. Rule and lines: `docs/archive-lifecycle-logging.md`. Tests:
  `ArchiveLifecycleServiceLoggingTests`.
- **Released documents: import, archive and storno audit (AB#9759, AB#9761, AB#9762, design note D10, D11).** An RT
  import of a new released document writes its outbound associations in the same import (same session) instead of
  refusing them; a document released before the import keeps its associations locked. A replace or import that sets
  `rtArchivedDateTime` on a released document, or leaves out its stored one or a stored state `Archived`, is refused
  (`rtState`), as a partial update that sets it already was. A numbered range
  whose stored `Release` cannot be read is not deleted or renamed and keeps a `Release` (fail closed). A refusal names
  each document once per operation, with all its refused changes. The lock tells two documents of one id in
  different collections apart, so an entity of another collection with the id of a released document never hides it. A guarded update that is skipped writes no `Storno`
  audit entry. Tests: `ReleasedDocumentImportLockTests`, `ReleasedDocumentLockTests`, `NumberRangeReleaseLockTests`,
  `StornoRulesTests`.
- **The released-document lock judges the stored type and every range write (AB#9759, AB#9760, design note D11, D13).**
  A replace or import that names a sibling type with the id of a released document is refused (`ckTypeId`); the storno
  rules judge the storno and the original by their stored type, so an update that names a sibling type cannot release a
  second storno and a `Cancels` association cannot name the configured storno type for a document of another type. A
  range with `Release` never shares its name with another range (stored with or without `Release`, or in the same
  batch), and an insert or import of a range without an id meets the name and fiscal-year rules like one with an id.
  Record-array item updates of `Periods` are judged on the resulting range, so they cannot lower a period counter or put
  a fiscal year in twice. Tests: `ReleasedDocumentSharedCollectionTests`, `NumberRangeReleaseLockTests`.

- **The released-document lock can no longer be stepped around (AB#9759, design note D13).** The lock takes the
  numbered types and their ranges from the subtree of the collection root and judges a target by its stored type, so an
  update, delete, import or association change that names a sibling type with the id of a released document is refused
  like one that names its own type (tenants without data policies and system sessions included). A write to a numbered
  range that moves a counter back (a lower `CurrentValue`, a lower or removed period, a `StartValue` above the next
  number, or anything after which it has not numbered any more) and a change or removal of its `RtWellKnownName` (update, replace, import) are refused with message 168. New
  `ReleasedDocumentNumberRefusal` (`Runtime.Engine.Repositories`, message 174 `RtReleasedDocumentNumberSupplied`,
  thrown as `ReleasedDocumentLockedException`) for a number a caller supplies on a range that numbers on release. Tests:
  `ReleasedDocumentSharedCollectionTests`, `NumberRangeReleaseLockTests`.

- **Security: an owner-scoped writer can no longer set the owner of a record to another subject (AB#10106).** Under an
  owned-only (`PolicyScope` OwnedOnly) Write grant on a type with a declared `ownerAttributePath`, the write guard
  (`DataPermissionWriteGuard`) checked only the owner of the stored record, never the owner value the change writes: an
  insert could plant a record in another user's scope and an update or replace could move an own record there. Now an
  insert, a replace and an update that carries the owner attribute must name the caller as owner (a missing value is
  refused); otherwise the whole change set is rejected with the new message **10106**. Full-scope grants, system
  sessions (blueprint seeds, pipelines, CK method handlers with service rights) and AuditOnly policies are unchanged.
  **Compatibility:** clients that create owned-only records without the owner attribute, or with another owner, are now
  refused; set the owner to the caller. Tests: `OwnedOnlyOwnerValueTests`.
- **Security: a caller RT import without roles fails closed; association edges and stored derived types are checked
  (AB#10108).** `ImportAsCallerAsync` with `RtImportCallerContext.Roles == null` now judges the caller as a caller
  without roles: every type with an enforced write policy is refused (4973) instead of being imported
  unchecked with a warning. An association edge counts as a write of its origin (an edge at an origin outside the bulk is
  refused when the caller may not write that origin); a stored record of a derived type is judged by the stricter access
  of the imported and the stored type. The stored records are read in one raw multi-id read per type and bulk
  (new `IRuntimeRepository.GetRawRtEntitiesByRtIdAsync`, implemented in `RuntimeRepositoryBase`) and only where a
  decision needs them. **Compatibility:** producers must pass the caller's roles (asset-repo `ImportRt` and bot-services
  do with AB#10108; `ImportRtCommandRequest.InitiatedByRoleNames` in octo-common-services); a queued import without roles
  into a protected type now fails. A stored record without `ckTypeId` under an owned-only grant on a type with a
  declared owner attribute no longer makes the write funnel throw a `PersistenceException`: a change is refused with
  4973 (owned-only Write) or answered as not found (owned-only Read). Tests: `ImportRtModelCommandDataPolicyTests`,
  `OwnedOnlyOwnerValueTests`.
- **RT import with the caller's roles applies the caller's data-permission write rules (AB#10106).** New optional
  `RtImportCallerContext.Roles` (`UserInitiated(subject, principalKind, roles)`). When set, `ImportAsCallerAsync` refuses,
  per bulk and before anything of it is written (the transaction is aborted), a type the caller may not write (4973),
  a record stored as another type of the collection or, under an owned-only grant, a stored (also archived) record of another owner (4973) and an owner value that is not the caller (10106;
  for a type without owner attribute a foreign `RtCreatedBy`, a missing one is stamped with the caller); one
  `ExchangeException` lists every offender. When `Roles` is null (the producers do not pass roles yet) the import is
  unchanged and logs a warning per protected type; the producers and the fail-closed switch follow in AB#10108. Tests:
  `ImportRtModelCommandDataPolicyTests`.
- **A replace no longer looks like a new entity to the pre-document modifications (AB#6209).** `BulkRtMutation` copied
  the target key's `RtId` and `CkTypeId` into the replace payload only after the `IPreDocumentModification<RtEntity>`
  pipeline had run. A replace whose payload carried an empty or another `RtId` (for example an entity from
  `CreateTransientRtEntityAsync` passed to `ReplaceOneRtEntityByIdAsync`) therefore reached the modifications as a new
  entity: the AutoIncrement modifier of engine-mongodb took a new number, overwrote the stored one and advanced the
  counter. The target key now goes into the payload before the modifications run; inserts keep their own `RtId`. Tests:
  `BulkRtMutationReplaceTargetKeyTests`.
- **Blueprint applies of several tenants at the same time no longer share one import state (AB#9803, security).** The
  tenant setup on startup applies blueprints to the child tenants in parallel through one `BlueprintService`, which held
  one `ImportRtModelCommand`. Every import reset the command's state, so a tenant import that started cleared the entity
  and association queues, the duplicate check and the guard entries of the import still running for another tenant:
  seed entities or associations could go missing in one tenant or be flushed into another tenant's session, and every
  overlap logged `Duplicate RtId ... within one import payload` for a seed without duplicates. `BlueprintService` and
  `BlueprintMigrationExecutor` now take a new command for every import from `Func<IImportRtModelCommand>` (registered by
  `AddRuntimeEngine`, transient), and the results read after the import (guard entries, skipped seed edges, archive
  column and formula changes) come from that command. Chosen over serializing the imports: the parallel tenant setup
  stays, and no lock can deadlock. Every log line of a blueprint apply (also the import's) carries `TenantId` and
  `BlueprintId` in a log scope, and the duplicate warning names the tenant. No CK model change; `IImportRtModelCommand`
  is unchanged.

- **The entity rule engine keeps the order of the input for inserts and replaces (AB#9753).** `EntityRuleEngine`
  validates a batch in parallel and collected the inserts in a `ConcurrentBag`, so `RtEntitiesToInsert` (and the
  replaces) came out in an unspecified order and auto-increment numbers of one batch were not handed out in batch
  order. Inserts and replaces are now returned in the order of the `IEntityUpdateInfo` list; the validation still runs
  in parallel. Test: `EntityRuleEngineTests.ValidateAsync_InsertsAndReplaces_KeepTheInputOrder`.

- **Parallel CK model builds no longer fail writing the catalog cache (AB#9305).** Two CK compile tasks of one solution
  (parallel MSBuild nodes) or parallel `octo-ckc` runs that wrote the same catalog cache at the same time failed about
  every third build on Windows with `UnauthorizedAccessException` ("Access to the path is denied") or an `IOException` in
  `CatalogFileIo.MoveIntoPlace`: only `IOException` was retried, for about one second, and a reader holding the cache open
  blocked the rename. Both caches are fixed - the **CK model catalog cache** (`CachedCatalog`) and the **blueprint catalog
  cache** (`CachedBlueprintCatalog`), which wrote a temp file in `%TEMP%` and then deleted
  and moved the cache, so a parallel reader could find no cache at all:
  - writers are serialized by a cross-process lock file next to the cache (`.<cache file>.lock`, kept like the index
    locks); the write stays a temp file next to the cache renamed into place, so a parallel reader sees the old or the new
    cache, never a partial one, and the last writer wins; no temp file is left behind (an older engine writing the
    same cache at the same time can still leave the `~RF*.TMP` backup files of the Windows `File.Replace` behind);
  - a rename that still fails (a writer of an older engine without the lock, a reader or virus scanner holding the file)
    is retried on `IOException` and `UnauthorizedAccessException` with a growing delay for up to 30 seconds; the
    netstandard2.0 build (MSBuild on .NET Framework) no longer checks for the target and then replaces or moves it, a
    lost race is retried instead;
  - readers copy the cache into memory and close it before parsing (a handle open on Windows blocks a writer's rename),
    open it with `FileShare.Delete`, and retry an open that meets a rename;
  - a write that still fails names the cache path and the type of the last error.
  No interface change. Builds pick the fix up with the next `Meshmakers.Octo.ConstructionKit.MsBuildTasks` package.

### Added

- **Catalog numbers for the CK model validation refusals (AB#8502).** The message catalog (`MessageCodes.json`) has four
  new entries, so a tool branches on the number instead of a work item id plus a free-text `reason`:
  145 `CkModelSystemReferenceMismatch` (`modelId`, `referencedModelId`, `installedModelId`), 146
  `CkModelDependencyNotResolvable` (`modelId`, `detail`), 147 `CkModelDraftUnreadable` (`detail`) and 148
  `CkModelInlineDraftTooLarge` (`detail`). The tenant validation of engine-mongodb, the draft validation of the asset
  repository and the MCP service use them instead of 8492 and 9005; the import's `ModelValidationException` texts stay
  unchanged.

- **Seed associations to entities the tenant does not hold yet are kept and written later (AB#9651).** A blueprint seed
  edge whose target (or origin) exists neither in the seed nor in the tenant used to be dropped for good (AB#5005); the
  pipelines of a blueprint lost their `Executes` edge to the Mesh Adapter when the platform enabled Communication only
  after the install (AB#9578). `BlueprintService` now keeps such edges in the tenant (`System/TenantConfiguration`
  `Octo.Blueprints.DeferredSeedAssociations`), reports them as a warning in the install or update result (message 73) and
  writes them with any later blueprint seed import of the tenant once both ends exist (message 74) - for example the
  service-managed `System.Communication` seed that brings the Mesh Adapter. Never over another target of a to-one role
  (fail closed when the multiplicity is unknown), never for identity roles or edges with attributes, forgotten when a
  later version of the blueprint no longer declares them and on uninstall; the store is updated in a transaction with
  retry on a write conflict; details in `docs/blueprints.md`.
  `IImportRtModelCommand` gets the default member `SkippedAssociations` (record `RtImportSkippedAssociation`).
  **Compatibility:** binary and source compatible - a default interface member and a new record; implementations written
  before it report no skipped edges, and nothing is kept then. Services that apply blueprints (asset repository) and those
  that apply service-managed blueprints (Communication Controller) need the new engine for the edges to be written.

- **The applied and updated blueprint notifications carry the CK model dependencies (AB#9578).**
  `BlueprintAppliedNotification` and `BlueprintUpdatedNotification` get the init-only property `CkModelDependencies`
  (distinct names, sorted ordinally). Apply: the CK model dependencies of the root blueprint and of every blueprint the
  resolution installs for it, dependencies the tenant already runs in a newer version included, before the stream-data
  gate (the need of the blueprint, not what the apply installed). Update: the CK model dependencies of the target version.
  Hosts that republish the notifications (octo-asset-repo-services) forward it, so services can switch on what a blueprint
  needs (System.Communication, System.Ai) without reading catalogs. **Compatibility:** binary and source compatible - a
  property, not a positional parameter, so the record constructors and `Deconstruct` are unchanged; a notification created
  by code compiled against an older engine has `null`, which consumers must read as "unknown".

### Changed

- **A sibling-type record is never written through another type, and a delete by abstract type answers a hidden
  and a missing record alike (AB#7212).** In a tenant with data-permission policies, an update, replace or delete
  by a non-system caller (or an association change at its origin) of a record that is stored as a type outside the
  addressed CK type's subtree (a sibling type sharing the collection) answers exactly like the same change of a
  missing rtId and writes nothing; before, such a record was written or deleted through the other type, also when the
  caller could not see it. The data-permission write guard judges a stored record only when it is stored as the
  addressed type or one of its derived types, so a caller with restricted read gets "entity not found" before the
  payload is validated, as for a missing record; a caller with full read gets the validation error of an invalid
  payload and otherwise "entity not found", as for a missing record. `DeleteOneRtEntityByRtIdAsync` with an
  abstract CK type:
  - an rtId that does not exist answers "entity not found" instead of returning silently, like the same call with a
    concrete type;
  - a record the caller may not see answers the same way, under the addressed abstract type and never under the
    concrete type it is stored as;
  - a record stored as a type outside the addressed subtree answers not found and is not deleted;
  - a caller the type write restriction refuses for the addressed type or one of its derived types is refused before
    any read, for an existing and a missing rtId alike.

  Callers without a visibility question (system sessions, tenants without data policies, full read grant) keep their
  answers for a missing record: an invalid payload is a validation error, a valid one is not found. Inserts are
  unchanged.

  Cost: system sessions and tenants without policies pay no extra read. Under policies, a valid change set pays one
  read per addressed CK type whose collection also holds concrete types outside its subtree (the targets the guard has
  already read are not read again); types with a collection of their own pay nothing.
- **A catalog server that never answers no longer hangs the CK build (AB#9388).** A GitHub Pages connection that was
  accepted but never sent response headers kept a CK compile at "Refreshing construction kit model library cache" for
  20 minutes and more: every catalog request waited 3 x 100 s (HttpClient's default timeout, two retries), the refresh
  treated a timed-out root index like an unreachable source and went on with the next request and the next catalog, and
  the 5-minute limit of `CkCompile`/`CkRestore` only stopped waiting while the request ran on. Now each attempt of a
  catalog request has its own timeout of 30 s (two retries), a request that times out in every attempt stops the refresh
  with a `ModelCatalogException` naming the catalog and the URL (`IsRequestTimeout`) - except for a reader that can ask
  the repository (token and API reads, e.g. a CI publish): its refresh flags the cache as unreachable, as for any
  failing mirror, and stops asking the silent mirror (no v3 root after a timed-out v2 root, no further indexes after a
  timed-out library or major-version index) - and the time limit of
  `CkCompile`/`CkRestore` (and an MSBuild cancel) cancels the refresh through a `CancellationToken`; a canceled
  `CkCompile` neither runs the compatibility gate nor publishes. A refresh that read a GitHub catalog only partly (a root
  index was read, another index failed) marks its cache as partial: `ListAsync` and `SearchAsync` of that catalog, and
  `IsExistingAsync(CkModelId)` for a version the partial cache lacks, then fail with `OCTO-CK202` naming the catalog
  and saying the condition is usually transient, instead of answering an incomplete inventory; the catalog manager's
  single-model lookups (`GetAsync`, `TryGetAsync`, `IsExistingAsync(CkModelId)`) go on with the next catalog and fail
  with that error only when no catalog holds the model. A cache of a source that
  was not reachable at all (offline, no internet, 5xx for the root index) answers as before, so offline machines keep
  listing their local and embedded models. A catalog that can ask its repository (token, API reads) keeps answering
  from the partial cache, because its readers that need a complete answer complete it from the repository (AB#6588). API (additive, no existing signature changes): the new
  interfaces `ICancellableCatalogRefresh` (implemented by `CachedCatalog`: the GitHub and local file system catalogs),
  `ICancellableCatalogCacheRefresh` (engine catalog service and catalog manager) and `ICancellableHttpClientWrapper`
  add overloads with a required `CancellationToken`; `ICatalog`, `ICatalogService`, `ICatalogManager` and
  `IHttpClientWrapper` are unchanged, so their implementations and fakes in other repositories keep compiling.

- **Generated C# implements interfaces of another CK model (AB#9096).** A type that implements an interface declared in
  another model (e.g. `System/Named-1` on `Basic/NamedEntity`) generated the short name `IRtNamed`, and the build failed
  with CS0246. The source generator now finds the other model's generated interface in the referenced assemblies and
  emits it fully qualified (`global::<RootNamespace>.Generated.System.v2.IRtNamed`), also in the explicit member
  implementations and in `extends` of interfaces. The consuming model project needs a reference to the C# package of the
  other model (for System: `Meshmakers.Octo.ConstructionKit.Models.System`); without it the generator reports the new
  error **OM1006** naming that package. Models without foreign interfaces generate unchanged code.

- **Uninstall: keeps only what is referenced from outside or edited (AB#8966, follow-up of #371).** On kb-test2 the uninstall
  of System.Ai.Builder erased 0 of 46 entities. The `Referenced` rule spread along the seed's own `LinksTo` links between
  pages, and `Edited` never fired because the comparison left out `TenantOwned` attributes. The rules are now:
  - `Referenced` means a direct reference from an entity outside the blueprint, plus the seeded to-one children of a kept
    entity (its versions) and the to-one parents of a kept entity (a kept version keeps its page), so no kept entity points
    to an erased one. Associations the seed declares between its own entities no longer spread a keep, and they go with
    the erased entities.
  - The uninstall comparison counts `TenantOwned` attributes.
  - An entity outside the blueprint that attaches itself to a seed entity through a to-one association (a tenant-written page
    version) marks it `Edited`.

  `BlueprintEntityComparer.Compare` gains `includeTenantOwned` (default `false`; the update rule is unchanged). No contract
  change. Rules: `docs/blueprints.md`, "Tenant-owned seed entities on uninstall".

- **Late stream-data deliveries recompute rollups only for the affected series, once per debounce interval (AB#9016).**
  Before, every late delivery marked the whole window dirty on the raw archive, and the next tick recomputed the rollup for
  that window over every series, then the whole cascade. Each run used a new generation and cleaned up the old one
  (prod-2 tenant `sbeg`: 57 jobs for one late day, 59-80 k rows each, 556 cleanup DELETEs and 6052 s of CrateDB time in two
  weeks). Now:
  - the dirty window carries the rtIds of the late rows (`ArchiveDirtyWindow.RtIds`), and the recompute range and the job
    carry them as `RtIdSet`. The orchestrator runs such a range as a **set-scoped refresh**: the new
    `IArchiveRecomputeExecutor.ExecuteScopedRefreshAsync` aggregates only those series again and writes them at the
    generation each row is read at today. No new generation, no pointer entry, no generation sweep; a bucket row whose
    source rows are gone is removed, as a full recompute removes it. Readers get the same
    values as after a full recompute of the window;
  - the obligations of late deliveries are held for `StreamData:Recompute:LateDataDebounce` (**new setting**, default
    `00:05:00`, `0` = off), stored as `NextAttemptAt` at attempt zero on the archive entity, so the hold survives replicas
    and restarts. As soon as the oldest is due, all held obligations of the rollup run together: one job per merged range
    over the union of its series (late deliveries for the same day merge into one job);
  - a write or a merged interval with more than `StreamData:Recompute:MaxScopedRtIds` (**new setting**, default `200`,
    `0` = off) distinct rtIds falls back to the unscoped recompute;
  - chained rollups inherit the set and follow without waiting for another debounce interval (a multi-level chain over
    one or more ticks). Manual recomputes, backfills and manual writes keep their scope and are not held back. An
    unscoped obligation absorbs the set-scoped ones that lie entirely inside its range; a partly covered one stays
    set-scoped. A set refresh also releases parked single-entity obligations of its series;
  - the active-job guard serialises the refresh with every other recompute of the rollup.
  - **Interface change (agent-operating-rules §2.4a):** `IArchiveRecomputeExecutor.ExecuteScopedRefreshAsync` is a new
    member with a default implementation (one rtId: scoped recompute; several: one unscoped recompute, as before AB#9016), so an implementation built against the
    previous contract still loads. The contract records got init-only properties (`RtIds`, `RtIdSet`) and keep their
    positional constructors. `RecomputeOrchestrator` keeps its previous constructor, which means no debounce; the new one
    takes `RecomputeLateDataOptions`. The engine-mongodb release that records the rtIds and implements the in-place refresh
    merges with or after this one.
  - Needs System.StreamData 1.26.0 (below). Rules: `docs/concept-rollup-recompute.md`, "Late deliveries (AB#9016)".

- **Series resolver prefers a rollup on long windows (AB#8993).** `SeriesResolutionPlanner` (behind `ISeriesResolutionService`
  and the asset repository's `resolveSeriesQuery`) used to return the raw base archive whenever its native resolution fit the
  requested points, so a 7-day chart at 800 points read 672 raw 15-minute windows per series instead of the 168 points of the
  hourly rollup (prod-2 tenant `sbeg`: 129 M-row raw archive, about 400 series per call). Now, when no rollup is fine enough, the
  finest compatible rollup is chosen (signal `ResolutionLimited`) as soon as it delivers at least
  `SeriesResolutionRequest.MinRollupPoints` points over the window (new init property, default 150, `0` = off, negative refused).
  A 1-day window keeps the raw data (hourly gives 24 points < 150). Rules: `docs/concept-resolution-aware-series-queries.md`, §4.2.
  - **Behaviour change:** for a 7-day window over 15-minute data with an hourly rollup, targets of 672 points and more now
    resolve to the hourly rollup (168 points, `ResolutionLimited`) instead of the raw archive (`Ok`). Targets below 672 points
    resolved to the hourly rollup before as well. Callers that need the old rule set `MinRollupPoints = 0`.
  - No interface change: `SeriesResolutionRequest` is a record (new init property with a default), the planner is internal.

### Added

- **Purpose-bound secret envelopes (AB#9127, stage 0).** `ISecretAttributeProtector` gains `Protect(string, SecretPurpose)` and
  `Unprotect(string, SecretPurpose, SecretAccessContext?)`. The purpose is added to the AES-GCM associated data of the `enc:v2`
  envelope, so a value protected for a purpose opens only for exactly that purpose and never as the value of a Secret attribute,
  and a Secret attribute value never opens for a purpose. The stored format is unchanged (`enc:v2:<kid>:...`), key rotation works as
  for every `enc:v2` value, and the purpose overload accepts only `enc:v2` (no clear text, no `enc:v1`). The new members have default
  implementations that throw `NotSupportedException`, so other implementations of the interface keep compiling. First consumer: the
  sealed pipeline-execution values of the communication controller (`ExecutionEnvelope`).

- **Uninstall removes unedited tenant-owned seed entities; dry run (AB#8966).** `IBlueprintService.UninstallAsync` used to keep
  every unlocked seed entity "as user data", so uninstalling `System.Ai.Builder` on kb-test2 erased 0 entities (46 pages and
  versions kept). Now a tenant-owned seed entity (`rtBlueprintLocked: false` in the seed) is erased when it still equals the
  seed of the installed version (the AB#8778 comparison, no stored hash) and it shares no association with an entity that
  stays (any entity of the blueprint's seed that stays; outside that seed, anything but its own seed-declared links); otherwise it is kept and listed in the new
  `BlueprintUninstallResult.TenantOwnedKept` with the reason `Edited`, `Referenced` (with `ReferencedBy`), `NotComparable` or `EraseFailed`.
  The new `DeletedEntities` lists what was erased. New `IBlueprintService.PreviewUninstallAsync` is the dry run
  (`DryRun = true`, nothing changed, no notification). Locked entities are erased as before; a reinstall adopts the kept
  entities and creates the erased ones once. Rules: `docs/blueprints.md`, "Uninstall".
  - **Behaviour change:** unedited, unreferenced tenant-owned seed entities are erased by an uninstall instead of kept.
  - Additive contract change: one new interface member (only `BlueprintService` implements `IBlueprintService`), new result
    properties with empty defaults.

- **Blueprint seeds: escape for runtime placeholders (AB#8995).** A seed value with `$${name}` is stored as the literal
  `${name}`, without a variable lookup and without the "Unknown blueprint variable" warning (message 27). Use it for
  placeholders that are filled at run time, such as notification templates (`${count}`) or KPI formulas. It applies to
  `rtWellKnownName`, string attributes, string lists and records / record arrays at any depth, also when the tenant has no
  blueprint variables. An unescaped unknown `${name}` still warns and stays unchanged. Rules: `docs/blueprints.md`,
  "Keeping a runtime placeholder".
  - **Minimum engine version:** the first libs release after r3.5.75 that contains AB#8995. Older engines do not know the
    escape: when `name` is a known blueprint variable they store `$` followed by its value, an unknown `$${name}` stays the
    literal `$${name}` (with message 27). A blueprint may use the escape only once every cluster that installs it runs that
    release or later.
  - **Behaviour change:** a seed string that already contained `$${` was written as `$` followed by the substituted variable
    (or with a warning). No blueprint in the monorepo or the public blueprint catalog contained `$${` on 2026-11-15.
