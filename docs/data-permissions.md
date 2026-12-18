---
description: The data-permission rule set and the public evaluator that every read and write path must use.
applies_to: src/Runtime.Contracts/DataPermissions/**, src/Runtime.Engine/Security/**, src/ConstructionKit.Contracts/DataTransferObjects/CkTypeWriteAccessDto.cs
---

# Data permissions: one rule set, one public check

## Data permissions: one rule set, one public check

Data permissions (policies of `System.Identity`, resolved per tenant by `IDataPermissionResolver`) are enforced on
the repository session by the caller's `RtSecurityContext` (subject, roles, `IsSystem`); a session without one is the
System context and bypasses everything. The rules live in exactly one place:

| Piece | Where | Role |
|-------|-------|------|
| `RtDataAccessEvaluator.Classify` | `Runtime.Contracts/DataPermissions` | pure classification Open / Allowed / OwnedOnly / Denied per type (+ base types) and action; AuditOnly view |
| `DataSecurityFilterFactory` | `Runtime.Engine/Security` | read filter: classifies with the evaluator, the query renders the ownership predicate; denied reads behave as not found |
| `DataPermissionRules` | `Runtime.Engine/Security` (internal) | shared by guard and evaluator: type classification, ownership predicate (`RtCreatedBy` or `CkType.ownerAttributePath`, String or StringArray owner set via `RtDataOwnership`, fail closed), owner-value and owner-set rules, audit events |
| `DataPermissionWriteGuard` | `Runtime.Engine/Security` (internal) | the write/delete funnel in `RuntimeRepositoryBase`: read visibility first, then batch write/delete checks per change set, atomic rejection, blueprint lock |
| `TypeWriteAccessGuard` | `Runtime.Engine/Security` (internal) | model-declared type write restriction (`writeAccess`: principal kinds and in-process channels), checked for every non-system session before the policy guard, on tenants with and without policies; message 144 (see "Type write restriction" below) |
| `IRtDataPermissionEvaluator` | `Runtime.Contracts/DataPermissions` (impl. `RtDataPermissionEvaluator`, registered singleton) | **the public question** "may this caller read / write / delete this entity (or type)?" |

`IRtDataPermissionEvaluator` is the only public way to ask (a gateway or any caller-bound surface must not copy
the classification):

- `EvaluateAsync(repository, caller, RtEntityId target, RtDataAction action, publishAudit = false, ct)` and
  `EvaluateTypeAsync(repository, caller, ckTypeId, action, publishAudit = false, ct)`.
- Result `RtDataPermissionVerdict { Decision, Reason, AuditOnlyViolation }`, no entity data:
  `Decision` = `Allowed` | `NotVisible` | `NotPermitted`. **`NotVisible` must be answered like a missing entity**
  (not found); `NotPermitted` is a refusal. `Reason` is a language-neutral code (`Open`, `Granted`,
  `GrantedAsOwner`, `AuditOnly`, `NoGrant`, `NotOwner`, `EntityNotFound`, `BlueprintLocked`).
- Entity level: visibility is decided first with the Read classification (what the read filter hides is
  `NotVisible` for every action, also when the entity does not exist and the verdict depends on it); then the
  action's own grant, ownership for owned-only grants and, for Write/Delete, the blueprint lock of opted-in
  types. The stored entity is read (raw, system session) only when the verdict depends on it.
- Type level (no entity, e.g. a static method): Read without any grant is `NotVisible`; Write/Delete without a
  grant is `NotPermitted`; an owned-only grant is allowed like the generic insert.
- System callers and tenants without policies are `Allowed` / `Open`. AuditOnly policies never refuse; the
  verdict carries `AuditOnlyViolation` and `publishAudit: true` publishes the same audit event the repository
  would (`DataPermissions.ReadViolation` / `WriteViolation` / `BlueprintLockViolation`). The default call has
  no side effect. (The evaluator does not publish the guard's AuditOnly visibility event of a write; its
  `AuditOnlyViolation` flag keeps the meaning of the write/read grant audit.)
- **Write requires visibility.** The write guard applies the evaluator's first step before any write/delete
  decision: for an update, replace or delete of an existing entity, and for an association change at its origin, the
  Read classification decides first (`DataPermissionWriteGuard.CheckVisibilityAsync`, same `DataPermissionRules`
  classification and ownership predicate as the evaluator and the read filter). No read grant on the (protected) type,
  or an owned-only read grant and the caller is not the owner, means the entity is invisible and the change is refused
  **as if it did not exist** (`RuntimeRepositoryBase.CreateEntityNotFoundException`, a virtual hook: the persistence
  layer overrides it with the exception its own write path raises for a missing entity, so a hidden and a missing
  entity are indistinguishable; the whole change set is rejected). The check comes before the write decision, so a
  hidden entity never answers "access denied". Inserts have no visibility question and stay allowed, and neither do the associations whose origin is inserted by the same change set (the parent link of a new file or folder: no stored entity exists yet, without this exemption every create-with-association by an owned-only or write-only role was refused as not found). Like the
  evaluator, an id without a stored entity is answered the same way as an invisible one when the caller's read access
  is restricted (so existence is never revealed, and an upsert/replace by a role without full read is refused for
  existing and new ids alike); with unrestricted read it is left to the normal write path. The stored entity is read
  (raw, once per entity) only for an owned-only read grant (or an AuditOnly read policy). AuditOnly policies never refuse: an AuditOnly read policy that would hide an entity publishes
  one `DataPermissions.WriteViolation` event per type (none additionally when the type's write audit already
  published); system callers and tenants without policies are untouched. **Compatibility:** a role that holds Write
  or Delete on a type but no Read (e.g. a custom role with only `files.manage`) can still insert but no longer
  update, replace or delete existing records of that type; grant the matching Read policy (the shipped
  `FileManagement` role has it). Tests: `DataPermissionWriteGuardVisibilityTests`; the matrix test
  `Entity_AgreesWithWriteGuard` now covers every cell, `NotVisible` included.
- **Stored type and delete by abstract type.** The guard's raw read (`StoredEntityCache` in
  `DataPermissionWriteGuard`) uses a stored record only when it is stored as the addressed type or one of its derived
  types (stored `CkTypeId`, compared like the read filter by `SemanticVersionedFullName` in `StoredTypeMatch`; a stored
  entity without `CkTypeId`, or an addressed type the CK cache does not know, counts as matching). A record of a sibling
  type sharing the collection is therefore missing for the visibility and ownership checks (restricted read: not
  found before validation, like a missing record). For every non-system caller, **with or without policies**
  (AB#10489, see "Stored-type invariant" below), the funnel
  then runs a **stored-type step after the rule validation, before anything is written**
  (`BulkRtMutationOptions.BeforeApplyAsync`, `StoredTypeTargets`): an update, replace or delete target, or either
  end of an association change, stored as a type outside the addressed subtree answers through `CreateEntityNotFoundException`,
  so it answers exactly like a missing target (after the same validation) and is never written or deleted through
  another type. It reads only types whose collection also holds concrete types outside their subtree
  (`StoredTypeMatch.SharesCollectionWithOtherTypes`, an unresolvable collection root counts as shared), one
  `DocumentsAsync` per such type, and reuses the guard's raw reads (`rawStoredEntities` of
  `DataPermissionWriteGuard.CheckAsync`); system sessions never run it, so
  `RecordArrayItemUpdateTests` (system session) keep their command count. `DeleteOneRtEntityByRtIdAsync` with an abstract type judges the type write
  restriction on the addressed type and its derived types before it reads the record, answers a missing rtId and a
  record outside the addressed subtree (`StoredTypeMatch.AcceptedStoredTypeNames`) through
  `CreateEntityNotFoundException` (it no longer returns silently), and refuses a hidden record under the addressed
  (abstract) type, never under the concrete type of the stored record. Callers without a visibility question (system
  session, tenant without policies, full read) keep the answers of before: an invalid payload of a missing record is a
  validation error. Tests: `HiddenEqualsMissingWriteTests`, `HiddenOrMissingAddressingTests`,
  `HiddenOrMissingAbstractDeleteTests`, `HiddenOrMissingPayloadTests`, `UnrestrictedCallerWriteTests` (real funnel,
  real `EntityRuleEngine`, in-memory collection).
- Tests: `RtDataPermissionEvaluatorTests` (matrix, agreement with the guard) in `Runtime.Engine.Tests`; the
  differential test against the real repository is `DataPermissionEvaluatorDifferentialTests` in
  engine-mongodb.

## Owner value under an owned-only grant

The ownership predicate decides which stored records an owned-only grant reaches. A write must also not **change**
whose scope a record is in, so under an enforced owned-only Write grant on a type with a declared `ownerAttributePath`
the owner value the change writes must be the caller:

| Change | Rule |
|--------|------|
| Insert | the value at the owner path must equal the caller's subject id; a missing value is refused |
| Replace | the same (a replace rewrites the whole document, so an omitted owner would be removed) |
| Update | only when the payload carries the owner path's top-level attribute (for `Owner.UserId` the `Owner` record, which an update writes as a whole); then the same rule |
| Delete | no owner value |

The stored owner is checked as before (`CheckOwnershipAsync`, message 4973). A refused owner value is message
**10106** (`DataPermissionRules.OwnerValueMessageNumber`): `Access denied: the owner-scoped data permission 'Write' on
'<type>' only allows the caller as owner; '<ownerAttributePath>' must name the caller and cannot be changed to another
subject.` The whole change set is rejected. The incoming value is read from the payload itself
(`DataPermissionRules.GetIncomingOwnerValue`: the attributes along the dotted path, nested records included, without the
CK cache; anything but a string is no owner). Types without a declared owner attribute are owned by `RtCreatedBy`,
which the write funnel stamps on insert and keeps on replace, so the rule has nothing to check there. Unchanged:
full-scope Write grants, system sessions (blueprint seeds, pipelines, CK method handlers running with service rights,
which may maintain an owner attribute from server-side data), AuditOnly policies, tenants without policies. A declared
write channel (`RtSecurityContext.WriteChannel`) does not bypass the rule.

**RT import, user path.** The import runs on a system session, so the funnel never sees the caller. When
`RtImportCallerContext.Roles` is set, `ImportDataPolicyEnforcer` applies the same rules to every bulk before it is
written: a type the caller may not write is refused (4973); the bulk write replaces by id within the collection root
(Insert replaces an archived record too), so the stored record is read raw by id (any stored type, archived included).
Before that, the stored-type step of AB#10489 (see [Stored-type invariant](#stored-type-invariant-ab10489)) refuses, for
every caller and with or without policies, an entity whose rtId is stored as any type other than exactly the imported
one, and an entity or edge target without a CK type. It answers like a missing entity (`RuntimeRepositoryException`,
not 4973), so the data-policy check below only sees records stored as exactly the imported type. Under an owned-only
grant a stored record whose owner, judged with the owner path of its own stored type, is not the caller is refused
(4973), and the owner value of the record as it will be written (after the caller-path preserve pass) must be the caller
(10106); for a type without owner attribute a foreign `RtCreatedBy` is refused and a missing one is stamped with the
caller. One `ExchangeException` lists every offender of the bulk; the transaction is aborted, so nothing of the file is
committed. AuditOnly policies publish one write-violation event per type.

AB#10108 completes the import path:

- **Roles from the producers.** The asset repository's `ImportRt` route puts the caller's roles (the same mapping as the
  export caller) into `ImportRtCommandRequest.InitiatedByRoleNames` (octo-common-services); bot-services passes them into
  `RtImportCallerContext.Roles`. An empty list is a caller without roles.
- **Fail closed without roles.** A caller import whose context carries no roles (`Roles == null`: an older producer, an
  old queued job) is judged as a caller **without roles**: every type with an enforced write policy is refused
  (4973), never imported as a system import; one warning per protected type names the caller's client id and the type, never the subject.
  Types without a write policy are unchanged.
- **Association edges.** An edge is a write of its origin, as in the funnel. The edges an import creates, and the
  to-one edges it replaces (`ReplaceToOneAssociationsAsync` deletes them), start at entities of the same bulk, which are
  decided first; the check runs before anything of the bulk is written or deleted. An edge whose origin is not part of
  the bulk is refused when the caller may not write that origin: Denied type, a record stored as another type, or under
  an owned-only grant a record of another owner or no stored record at all (4973). An edge target stored as a type
  outside the named target type's subtree is dropped like an edge to a missing target (AB#10499, see "Stored-type
  invariant"); the rest of the file is imported.
- **Stored derived type.** Since AB#10489 an import under a base type of a stored derived record is refused by the
  stored-type step (an upsert must name exactly the stored type), answered like a missing entity, before the data-policy
  check. The data-policy check still judges by the stricter of the imported type's and the stored type's access
  (Open < Allowed < OwnedOnly < Denied); with the stored-type step in front, the two types are the same.
- **Batched read.** The stored records are read with `IRuntimeRepository.GetRawRtEntitiesByRtIdAsync` (raw by id within
  the collection, any stored type and state), once per type and bulk in chunks of 500 ids, and only where a decision
  needs them: an owned-only grant, a collection that holds types outside the imported type's subtree, or a derived type
  with stricter access. A type alone in its collection subtree with no stricter derived type is not read by this check.
  The stored-type step reads the records of a type with derived types or in a shared collection once per bulk itself.
- **Stored record without a CK type (also the write funnel).** A stored record without `ckTypeId` cannot be resolved
  along a declared owner attribute path; `DataPermissionRules.IsOwnedBy` then answers "not owned" (before, the path
  lookup threw). The write funnel refuses a change of such a record under an owned-only Write grant with message 4973
  ("the stored entity has no CK type, so its owner cannot be judged") and answers not found under an owned-only Read
  grant. The caller import refuses an upsert over such a record in the stored-type step, answered like a missing entity,
  wherever the record is read: in a shared collection, or when the imported type has derived types. Only for a type
  alone in its collection with no derived type is the record not read there; the data-policy check then judges it as the
  imported type, as before.

Tests: `OwnedOnlyOwnerValueTests` (real write funnel: insert, update, replace, nested path, change set, write channel,
system session, full-scope grant), `ImportRtModelCommandDataPolicyTests` (caller import with roles and without roles
(fail closed), association edges, stored derived types, records without type, batched reads, YAML and JSON bulks, system
path).

## Owner sets: several owners per record

A type may declare an `ownerAttributePath` whose terminal attribute is a **StringArray** (the path may still walk
single-valued records, e.g. `OwnerUserIds` or `Care.TherapistIds`). The record is then owned by **every subject in the
list**: an owned-only grant reaches it when the caller's subject id is an element (`RtDataOwnership.IsOwnedBy`, public in
`Runtime.Contracts.DataPermissions`, used by the write funnel, the evaluator and the asset repository's large binary
download). An empty list, a missing value or a list with a non-string element is owned by nobody on these paths (fail closed; the read filter: see the known limitation below). The read
filter is unchanged: the renderer writes one equality on the stored field, which MongoDB matches when any element of the
array equals the subject, and the implicit owner index becomes a multikey index. Every read path that uses the filter
(GraphQL queries, counts, navigation, deep-graph and query exports on a caller-scoped session) and the CK method gateway
(`CkMethodTargetAccessChecker` -> `IRtDataPermissionEvaluator` after loading the target) follow the owner set.

**The declared terminal decides, and an unresolved path owns nothing.**
`RtDataPermissionCkTypeHelper.GetOwnerAttributeKind` classifies a type as `CreatedBy` (no owner path, or a type the CK
cache does not know), `Single` (String terminal), `Set` (StringArray terminal) or `Unresolved` (a declared path whose
segment, record or terminal value type cannot be resolved in the CK cache). `RtDataOwnership.IsOwnedBy` reads the value
by that kind: under `Single` only a string is an owner (a stored list is no owner, as before owner sets), under `Set`
only a list is an owner set (a stored single string is no owner), under `Unresolved` nobody owns the record. The write
funnel and the caller import never fall back to the single-owner rule for an `Unresolved` path: an owner-scoped change
that carries the owner attribute is refused (10106), and an update of a stored record answers not found (the ownership
check fails). Tests: `OwnedOnlyOwnerSetTests` (`GetOwnerAttributeKind_FollowsTheDeclaredTerminal`, the nested path
`Care.TherapistIds`, the unresolved path, both wrong shapes).

**Known limitation: values only a trusted writer can store.** The read filter is one MongoDB equality and does not know
the declared shape. A list stored under a String owner attribute, a single string stored under a StringArray, or a list
with a `null` element such as `[T1, null]` is matched for the string elements by queries and counts, while the by-id
paths (write funnel, evaluator and CK method gateway, large binary download) treat it as owned by nobody. Owner-scoped
writers cannot store these shapes (the owner-set rule refuses them); only a full-scope grant or a system session can,
and the subjects a query then shows the record to are subjects named in the value.

**The owner set cannot be changed by an owner-scoped writer.** Under an enforced owned-only Write grant
(`DataPermissionRules.IncomingOwnerSetIsAllowed`, message **10106**, text `... cannot change the owner list '<path>'; a
new entity must list only the caller, a change must keep the stored owners.`):

| Change | Rule |
|--------|------|
| Insert | the list must contain exactly the caller (duplicates ignored); a missing list, a single string, another subject are refused |
| Update | only when the payload carries the owner attribute; then the list must equal the stored list as a set (order and duplicates ignored) |
| Replace | always carries the list; it must equal the stored list (a replace without a stored record: exactly the caller) |
| RT import (caller path) | as Replace, against the stored record read by the import |

Whether the caller is in the stored list is the ownership check (4973 / not found), as before. Full-scope Write grants
and system sessions may write any list.

**Who maintains the list.** The engine does not derive the list from associations. Keeping it current is the duty of
the CK method that changes the relation (in a clinic app: assigning a therapist to a patient): its handler runs with service
rights, reads the links (for example `TreatedBy`) and the linked accounts, and writes the list from that server-side
data, never from a caller parameter. A generic association write that relinks records without that method leaves the
list unchanged, so the newly linked user does not see the record until the method runs (stale but fail closed). Give
the relation's generic association writes only to roles that also call the maintenance method (or run it from the
same pipeline). The owner attribute itself cannot be `Hidden` or `MethodOnly` (compiler message 105); owner-scoped
callers are kept from changing it by the owner-set rule above.

**Compatibility.** Additive: String owner attributes behave exactly as before. A model that declares a StringArray owner
attribute on any type carries `minEngineVersion` `CkEngineVersion.MultiValuedOwnerMinEngineVersion` (3.5.90), so an older
engine refuses it with message 126 instead of comparing the list as a single string.

**Migrating from a single owner field** (an app that started with a String `OwnerUserId` kept current by CK methods):

1. Add a StringArray attribute (e.g. `OwnerUserIds`) to the type and switch `ownerAttributePath` to it in a new CK model
   version (a minor version: `ownerAttributePath` changes are classified by the semver classifier; the model now needs
   engine 3.5.90). Keep the old String attribute for one version.
2. Let the maintenance method write the list instead of the single value.
3. Backfill once with the maintenance method (system session) for every record: the list from the current links, or
   `[OwnerUserId]` where the links are not modelled yet. Until the backfill ran, a record without a list is visible to
   nobody with an owner-scoped grant (fail closed); run it in the same deployment as the model update.
4. Remove the old String attribute in the next model version. No platform data migration is needed.

Tests: `OwnedOnlyOwnerSetTests` (write funnel: co-owner write, stranger not found, insert/update/replace of the list,
full scope, system session, write channel, evaluator), `ImportRtModelCommandDataPolicyTests` (owner sets on the caller
import), `InheritanceResolverOwnerAttributeTests` (StringArray accepted, IntArray refused, engine minimum),
engine-mongodb `OwnerSetEnforcementTests` (real MongoDB: reads by type, id and count, navigation, writes, relink and the
maintenance pattern), asset-repo `OwnerSetDataPermissionTests` (GraphQL query, create and update, method gateway).

## Stored-type invariant (AB#10489)

**Invariant.** A non-system write that targets an existing entity by rtId (update, replace, delete, either end of an
association change, a filter write, a bulk-import or RT-import upsert) changes it only when the entity is stored as the
named `ckTypeId` or a type derived from it - on every tenant, with or without data-policy rules. Otherwise nothing is
written. An update, replace, delete or association change is answered exactly like a write of a missing entity
(AB#7126). For an association end that is the graph validation's answer for a missing end (message 9,
`EntityNotFound`): for a caller session `GraphRuleEngine.GetEntitiesAsync` treats an end stored outside the named
type's subtree (or without a stored type) as missing, so one code path answers both, with the same messages and count.
A create or upsert cannot be answered like a missing rtId: a missing rtId is created, so its refusal differs (see the
known limitations below).

**Why.** A type derived directly from `System/Entity` is a collection root, and every type below it shares its
collection (for example every configuration type of every model under `System/Configuration`: the `System.Ai`
governance types next to `MqttConfiguration`). The persistence writes by `_id` within that collection. `writeAccess`
and the default writer rule judge the **named** type (with its derived types); before AB#10489 only tenants with
data-policy rules judged the stored type, so on a tenant without rules a caller could name an unguarded sibling and
rewrite or delete a guarded entity (lane repro: a client without roles rewrote `AiToolPolicy.approvalMode`,
`Agent.enabled` and the `Mandate` grants through MCP by naming `MqttConfiguration`). With the invariant the stored type
lies in the named type's subtree, so `writeAccess` and the default writer rule judge the stored type as well.

**Where it holds.**

| Path | Check |
|---|---|
| Write funnel (`ApplyChangesAsync`, `UpdateOneRtEntityByIdAsync`, `DeleteOneRtEntityByRtIdAsync`, ... - GraphQL, REST, MCP, adapters on caller sessions) | `StoredTypeTargets` in `BeforeApplyAsync`, after the type-only checks and the rule validation; both ends of every association change, also an end the same change set inserts; a replace, and an insert written in bulk mode, with the exact type (AB#10499, below). Before it, the graph validation answers an association end stored outside the named subtree like a missing end (caller sessions) |
| Filter writes (engine-mongodb `Mutation`) | the match filter carries the `ckTypeId` pre-filter of the named type's subtree, like every read; a sibling or untyped record never matches. This part ships in engine-mongodb (PR 304, same release as this engine package); an engine package without it leaves filter writes open |
| `BulkInsertRtEntitiesAsync` (upsert), `BulkRtAssociationsAsync` | `StoredTypeTargets` before the batch, non-system sessions |
| RT import, caller path (`ImportAsCallerAsync`, runs on a system session) | YAML: the whole file before the first write; JSON: each bulk before it is written (one transaction). An entity stored as another type fails the import; an association edge whose target is stored as another type is dropped like an edge to a missing target (AB#10499, below) |

**Creates, replaces and upserts name the exact type.** A write that replaces the whole stored record writes it as the
named type, and the type checks judge a create as exactly the named type (`ExactType`). So an existing record of such a
target must be stored as exactly that type, not as a type derived from it (`exactType` of `StoredTypeTargets`): naming
a concrete base type must not turn an entity of a derived type with a stricter `writeAccess` block or another writer
set into a base record. This holds for the bulk import and the RT import (create or replace), and since AB#10499 in the
write funnel for every **replace** and for an **insert written in bulk mode** (`BulkRtMutationOptions.UseBulkMode`: the
bulk write replaces an archived record under the rtId with `InsertOnly`, any record with `Upsert`). A plain funnel
insert never overwrites: the persistence refuses an rtId stored in the collection (any type, archived included) with
its duplicate-key error, the same answer whatever the stored type (engine-mongodb
`StoredTypeWriteInvariantIntegrationTests`). For a named type with derived types this reads the record even where the
collection holds no type outside the subtree. An update, delete or association end accepts the subtree; there
`writeAccess` and the default writer rule judge every derived type of the named one (tested for both, AB#10499).

**RT import edge targets (AB#10499, decided by Odin 2026-12-03, option A).** On the caller path an association edge
whose target rtId is stored as a type outside the named type's subtree is answered exactly like an edge to a missing
target: the dangling-edge filter (AB#5005) drops it, with the same audit event and the same entry in the skipped
associations; the entity of the file is imported, nothing is attached to the stored record, and the refusal is counted
(`rt_import`). Before, the import failed for such a target while an edge to a missing target was dropped, so a caller
learned that the rtId exists. A named type the CK cache does not know still fails the import (whether or not the rtId
exists). Refusing a missing target instead (option B) would have broken partial imports and JSON forward references.

**Fail closed.**

- A named type the CK cache does not know counts as stored as another type. In the write funnel the entity rule
  validation refuses an entity change of such a type first (message 3, `CkTypeIdNotFound`); the step itself refuses
  it on the association, bulk and import paths.
- A stored record without a `ckTypeId` counts as stored as another type wherever the record is read
  (`StoredTypeMatch.IsStoredStrictlyAsAcceptedType`): in a shared collection, or for a create or upsert of a type with
  derived types. A type alone in its collection reads nothing, so its untyped records are not judged here.
- A write that names no CK type for an entity or an association end (a bulk-import record, an RT-import entity or edge
  target) is refused before anything is written: `RuntimeRepositoryException` "the write target '<rtId>' names no CK
  type".
- A concrete type without a resolvable collection root (an inconsistent CK cache) counts as sharing its collection and
  is read; only an **abstract** type above the collection roots skips the read.

Every refusal is counted in `octo.datapermissions.stored_type.refusals` (meter `Meshmakers.Octo.DataPermissions`,
labels `path` = `write_funnel` / `bulk_import` / `rt_import` / `graph_validation` (a caller's association end the
graph validation answers like a missing one, AB#10499) and `reason` = `another_type` / `unknown_type` /
`untyped_record` / `untyped_target`; no tenant, subject, type or id label).

**Cost.** One raw `DocumentsAsync` per named type and change set, only for a type whose collection holds a concrete type
outside its subtree, and for a create or upsert of a type with derived types; none otherwise, and none for an abstract
type above the collection roots
(no record there can lie outside its subtree; a record of a type removed from the model carries no restriction the CK
cache knows). The data-permission guard's raw reads are reused. System sessions (pipelines on system sessions,
blueprint seeds, migrations) are not judged.

**Attribute access (decided).** The attribute access check (`ReadOnly`, `MethodOnly`, `Hidden`) may keep judging the
named type: under the invariant the stored type is the named type or derived from it, and a derived type inherits the
attributes of its base, so the named type's view of an inherited attribute is the stored entity's view. A derived type
cannot tighten the access of an inherited attribute: re-assigning it is a compile error (message 12,
`CkTypeIdAttributeIdNotUniqueByInheritance`; a second attribute of the same name is message 13), tested by
`CkV2CompileTests.DerivedType_CannotTightenTheAccessOfAnInheritedAttribute_FailsWith12`. Attributes a derived type adds
are not in the named base type's graph; the engine funnel has no attribute access check of its own (GraphQL exposes
the named type's input, creates and upserts of the imports name the exact type).

**Known limitations.**

- **Upsert existence oracle.** A bulk-import or RT-import upsert (and a bulk-mode funnel insert) of an rtId that does not exist creates the entity,
  while an rtId stored as another type is refused. A caller who may write the named type therefore learns that an rtId
  it already holds exists under another type. The answers cannot be made identical without creating a second record
  under the same `_id`. The oracle needs a known ObjectId (not guessable), reveals no content and writes nothing. The
  type-only checks (`writeAccess`, the default writer rule) run first, on the JSON path over the whole file before any
  bulk, so a caller they refuse learns nothing (tested: `ImportRtModelCommandStoredTypeTests`
  `Json_ACallerTheTypeOnlyChecksRefuse_GetsTheSameAnswerForAStoredAndAMissingRtId`). An RT-import edge target is no
  oracle any more (above).
- System sessions (pipelines on system sessions, blueprint seeds, migrations) are not judged.
- **Exception details in Development.** A refused write and a write of a missing rtId carry the same message and codes,
  but not the same stack trace: a host that exposes exception details (asset-repo GraphQL `extensions.details`, on in
  the Development environment or with `GraphQl:ExposeExceptionDetails=true`) shows where the refusal was raised. Keep
  details off on shared environments (the default outside Development).

**Tests.** `StoredTypeWriteInvariantTests` (the five governance rewrites of the repro, the MCP update and delete paths,
replace, a replace named as a concrete base of a stored derived type, a bulk-mode insert with a guarded rtId, both
association ends, an end inserted in the same change set, default writer rule in Enforce (also through a concrete base
whose derived type has another writer set), fail closed for
an unknown named type (rule validation in the funnel, the step on the bulk path), an untyped record, an untyped bulk
entity and a concrete type without a root, bulk import,
controls, the refusal counter), `HiddenOrMissingAddressingTests` (without policies), `ImportRtModelCommandStoredTypeTests`
(YAML, JSON, an edge target stored as another type answered like a missing target, the bounded upsert oracle, untyped
entity or edge target), `CkV2CompileTests` (no tightening of inherited access), `GraphRuleEngineTests` (a caller end
stored as another type answered like a missing end, and counted),
engine-mongodb `StoredTypeWriteInvariantIntegrationTests` (funnel, delete by id, filter writes, raw reads of archived
records, and a sibling-stored association end answered exactly like a missing one, on MongoDB with the real graph
validation).

## Type write restriction (`writeAccess`)

A CK type can restrict **who may write** its runtime entities: create, update, replace, delete, and change
association edges at either end. The restriction is declared in the model, enforced by the engine on every
caller-scoped write path (GraphQL mutations, REST, the user path of `ImportRt`) and ignored by system writes
(pipelines, blueprint seeds, migrations).

Sources: `CkTypeWriteAccessDto` (Contracts), `ElementResolver.CheckWriteAccess` (compiler, message 143),
`TypeWriteAccessGuard` (Runtime.Engine/Security, message 144), `RuntimeRepositoryBase.ApplyChangesGuardedAsync`,
`ImportRtModelCommand.PreflightTypeWriteAccess`.

### Model syntax

```yaml
types:
  - typeId: KnowledgePage
    derivedFromCkTypeId: ${System}/Entity
    writeAccess:
      principals: [ Interactive ]              # Interactive and/or Client
      channels: [ System.Ai/KnowledgeTools ]   # trusted in-process channels, <namespace>/<name>
```

| Key | Values | Meaning |
|-----|--------|---------|
| `principals` | `Interactive`, `Client` (case-sensitive) | a signed-in user / a client-credentials service principal may write |
| `channels` | `<namespace>/<name>`, e.g. `System.Ai/KnowledgeTools` | a session that service code opened on this channel may write |

A write is **allowed** when the caller's principal kind is listed **or** the session carries a listed channel.
There are no client ids in the model: client ids are tenant- and cluster-specific, and a channel is a marker that
in-process service code sets on the session it opens (`RtSecurityContext.WithWriteChannel`); it never comes from a
token, a header or other caller input.

Rules:

- **Requires `ckLanguage: 2`** (message 90 otherwise).
- **Inheritance:** derived types inherit the block. When a derived type declares its own block, **every** block along
  the inheritance chain must admit the write (a derived type can narrow, never widen).
- **Associations:** an association change counts as a write of the entities at **both** ends; an edge with a
  restricted entity at either end needs the caller to be admitted by that type.
- **System sessions** (`RtSecurityContext.System`, plain `IOctoSession`) and the system path of the RT import
  (blueprint seeds, `ImportAsync` without caller) are never restricted.
- **Unrestricted types** (no block) ignore the principal kind entirely.

### Principal kind

`RtSecurityContext.PrincipalKind` (`RtPrincipalKind`: `Unknown` | `Interactive` | `Client`) and
`RtImportCallerContext.PrincipalKind` carry what the service that opened the session knows about the caller. The
default is `Unknown`. **For a restricted type `Unknown` is refused (fail closed)**; it is admitted only through a
listed channel. Services that open caller-scoped sessions set the principal kind from the caller's token
(`RtSecurityContext.ForUser(subject, roles, principalKind)`, `RtImportCallerContext.UserInitiated(subject,
principalKind)`); the engine never derives it.

### Compiler validation (message 143)

`Type '<type>' declares an invalid 'writeAccess': <reason>` for:

- a block with neither `principals` nor `channels`,
- an empty `principals` or `channels` list,
- an unknown principal kind,
- a channel that is not `<namespace>/<name>` (letters, digits, underscore; each part starts with a letter; the
  namespace may contain dots),
- a duplicate entry.

Unknown keys inside the block are refused by the schema (message 27).

### Runtime refusal (message 144)

`Write refused: the <operation> of entity '<rtId>' of type '<type>' is restricted by the 'writeAccess' of type
'<restricting type>'. The caller is principal '<kind>' on channel '<channel>'; only the principals [..] or the
channels [..] may write it`

Parameters: `operation` (`create`, `update`, `replace`, `delete`, `create or replace`, `association change`),
`rtId`, `ckTypeId`, `restrictingCkTypeId`, `principalKind`, `channel`, `principals`, `channels`.

- Repository write funnel (`ApplyChangesAsync` and the single-entity writes built on it): checked for every
  non-system session, on every tenant (with or without data policies), **before** the data-permission guard; the
  whole change set is rejected atomically with a `RuntimeRepositoryException` whose `OperationResult` carries the
  144 messages. The check judges types only, never a stored entity, so it reveals nothing about existence; the
  stored-type invariant (AB#10489, above) makes sure the stored entity lies in the judged subtree. A create names the exact type; for an update, replace, delete and both ends of an association the named
  type may be a base of the stored entity's type, so the blocks of every derived type are checked as well (write
  through the concrete type when a derived type is more restricted).
- Filter-based writes (`UpdateOneRtEntityAsync` / `UpdateManyRtEntityAsync` / `ReplaceOneRtEntityAsync` with a filter,
  `DeleteOneRtEntityAsync` / `DeleteManyRtEntitiesAsync`): checked in `RuntimeRepositoryBase` for non-system sessions
  before the persistence layer runs, against the given type, its base types and every derived type.
- Bulk import paths (`BulkInsertRtEntitiesAsync`, `BulkRtAssociationsAsync`): checked for non-system sessions.
- RT import, user path (`ImportAsCallerAsync`): preflight over the whole file (YAML list or the first pass over the
  JSON bulks) before the first write; one `ExchangeException` with message number 144 lists every offender.

### Compatibility

- **Additive.** Models without the key compile byte-identically and keep their `minEngineVersion`; types without the
  block behave exactly as before.
- **minEngineVersion:** a model that declares the block on any type carries
  `CkEngineVersion.WriteAccessMinEngineVersion` (`3.5.71`), so an older engine refuses the model with message 126
  instead of ignoring the restriction (see `ck-versioning.md`).
- **SemVer row T8:** adding, removing or changing a block is Minor + `requiresAcknowledge`, marked behavioural
  (`ck-semver-rules.md`).
- **Schema:** the `writeAccess` key reaches model authors only through the schema publish path (`docs/ck-schema-and-json-serialization.md`, "JSON
  schema publish path"); a catalog model must not use it before the schema release.
- **Persistence:** the block is stored on the tenant's CK type document (engine-mongodb, `CkType.WriteAccess`,
  reflection round-trip gate); without it a tenant would not enforce the restriction.

### Tests

`CkTypeWriteAccessResolverTests` (143, 90), `CkV2CompileTests.WriteAccess_*` (compile, YAML round trip, graph,
docs, minEngineVersion, invalid blocks), `CkEngineVersionTests` (`*WriteAccess*`), `PublicSurfaceRowTests.T8_*`,
`TypeWriteAccessGuardTests` (principal kinds, channels, Unknown, inheritance, associations, message),
`TypeWriteAccessRepositoryTests` (write funnel, system session, bulk insert, atomic rejection),
`ImportRtModelCommandTypeWriteAccessTests` (caller path YAML/JSON, associations, system path, unrestricted tenant).

## Default writer rule (types without an enforced data policy)

A type that no **enforced** data policy targets used to be open: every authenticated principal with a write scope could
create, update and delete its entities, also a client without any tenant role. A `writeAccess` block that admits a
principal kind (`principals: [Interactive, Client]` on `System.Communication/DeployableWorkload`, `[Client]` on the
System.Ai quality types) narrows the kind, not the person: every client is a `Client`. The default writer rule closes
that gap. A **non-system** caller writes such a type only when it holds a role of the type's **writer set**:

| Roles | Types |
|-------|-------|
| `TenantManagement`, `Development`, `DataModelManagement`, `CommunicationManagement` | every type |
| `DashboardManagement` | in addition, types of `System.UI` |
| `BotManagement` | in addition, types of `System.Bot` |
| `ReportingManagement` | in addition, types of `System.Reporting` |

A type admits the model roles of its own CK model **and of the models of its base types** (a type deriving from a
`System.UI` type is written by `DashboardManagement` too). A role that an **AuditOnly** data policy grants for the action
on the type admits the caller as well, so a policy in its audit phase does not lock out the roles it is about to enforce.

Sources: `RtDefaultWritePolicy`, `RtDefaultWriteOptions` (Runtime.Contracts/DataPermissions), `DefaultWriteGuard`
(Runtime.Engine/Security, message 178), `RuntimeRepositoryBase.CheckDefaultWritersAsync`,
`ImportRtModelCommand.PreflightDefaultWritersAsync`.

### What stays as it was

- Channel writes: a session on a write channel that **every** `writeAccess` block along the chain lists writes without a
  role (`System.Ai/AgentHosts`, `System.Ai/DecisionRegister`, `System.Ai/SessionRegistry` and the other channels). The
  type write restriction runs first and keeps refusing what its blocks do not admit; a caller it admits only by its
  principal kind needs a writer role as well.
- Types an enforced data policy targets: the default writer rule skips them on every path. The data-permission write
  guard decides on the write funnel (its grants, owned-only rules and visibility, also for roles outside the writer set);
  on filter writes and bulk imports it does not run, as before this change.
- System sessions (pipelines, blueprint seeds and installs, migrations, the system path of the RT import): never judged.
- Reads: not affected.

### Replacement writer sets per type (AB#10487)

Some types need a **narrower** writer set than the broad one: the `System.Communication` types that decide what a deploy
installs or where it goes. For them the rule takes a **replacement writer set** per type, which applies to the type and
every type derived from it (also in another model):

| Type (and its derived types) | Writer set |
|------------------------------|------------|
| `System.Communication/DeployableWorkload` (Adapter, Application, AdapterPool, ...) | `CommunicationManagement`, `TenantManagement` |
| `System.Communication/DeploymentSite` | `CommunicationManagement`, `TenantManagement` |
| `System.Communication/HelmRepositoryConfiguration` | `CommunicationManagement`, `TenantManagement` |
| `System.Communication/ServiceAccountConfiguration` | `CommunicationManagement`, `TenantManagement` |
| `System.Communication/AiConfiguration` | `CommunicationManagement`, `TenantManagement` |
| `System.Communication/McpConfiguration` | `CommunicationManagement`, `TenantManagement` |

**Token-deciding configurations (AB#11194).** `AiConfiguration`, `McpConfiguration` and `ServiceAccountConfiguration`
decide which account a pipeline uses and where its tokens go (`RtDefaultWritePolicy.TokenDecidingTypes`). Their entries
are always enforced: `Mode`, `TypeRolesMode` and `TypeRolesModeByType` cannot stage them in `AuditOnly` or switch them
off, every rule carries them (also one built without replacement writer sets, such as `RtDefaultWritePolicy.Off`), and
a configured `RolesByType` entry for one of them only narrows `CommunicationManagement`, `TenantManagement`. This holds
for every write path. Both ends of an association are judged, so every association to one of these types is refused
for such a caller, whatever its role or origin: a pipeline's `Uses`, an adapter's `PipelineServiceAccount`, an AI
agent's `UsesAiConfiguration`. Unlinking is judged like linking: when an RT import points a to-one role at another
target, the old target of a replaced edge to one of these types (or a type derived from them) is judged like a link,
and the import is refused before the stored edge is deleted when the caller may not write it. Replaced edges to other
types are not judged, as before. What changes for tenants: a user, client or pipeline that holds `Development` or
`DataModelManagement` but neither `CommunicationManagement` nor `TenantManagement` can no longer create, change or
delete these three types, nor link anything to them (message 179). Grant one of the two roles to whoever maintains AI, MCP and service-account configurations. System
sessions and blueprint seeds are not judged, so seeded configurations still install.

Rules:

- **Replacement, not addition**: the broad roles (`Development`, `DataModelManagement`), the model roles and a role an
  AuditOnly data policy grants do not admit a caller to such a type. An enforced data policy that targets the type
  still decides on its own as well (both must pass); unlike the broad set, the replacement set is not skipped for it.
- **A derived type can only narrow**: when several types along the base chain have an entry, the caller needs a role
  of **every** entry. An entry `Custom/EdgeWorkload: [DataModelManagement]` below `DeployableWorkload` therefore
  admits nobody but a caller holding both, never a DataModelManagement-only caller.
- Every write path the broad rule runs on (write funnel, filter writes, bulk import, caller path of the RT import), so
  generic GraphQL, REST ImportRt, MCP CRUD tools and mesh adapter pipelines are judged by one rule. Types other than the
  listed ones (pipeline configurations such as `MqttConfiguration`, runtime state, triggers) keep the broad set.
- System sessions and channel writes listed by every `writeAccess` block stay unjudged, as for the broad set.
- **Own staging mode** `TypeRolesMode` (default **AuditOnly**): a caller that holds a broad role but no role of the
  replacement set is judged in `TypeRolesMode`; a caller that holds no broad role either is judged by the stricter of
  `Mode` and `TypeRolesMode`. With the defaults (both AuditOnly) no write of the other entries changes on an existing
  cluster (the token-deciding configurations above are always enforced); the survey
  line and the counter below name every would-be refusal (`... ({type} writer set)`).
- A write that names a base type is judged on the base type **and every derived type**, and the strictest judgement
  counts (Enforce before AuditOnly): an AuditOnly violation of the named base type never hides an Enforce violation of
  a derived, guarded type.
- An entry still in AuditOnly does not admit on its own: a caller that holds a role of the replacement set but none of
  the broad set is refused while the broad rule is enforced; only an enforced entry replaces the broad set.
- **Undefined modes fail closed**: a `Mode`, `TypeRolesMode` or `TypeRolesModeByType` value that is not `Off`,
  `AuditOnly` or `Enforce` (e.g. a numeric value an environment variable binds) is taken as `Enforce`; the host logs one
  warning at start naming the settings, never their values.
- **Fail closed on configuration**: a `RolesByType` or `TypeRolesModeByType` key that is not `Model/Type` (or
  `Model_Type`) makes the rule refuse to start (`ArgumentException` naming the key), because a set map replaces the
  default entries and a dropped key would remove a protection silently. A key that parses but names no existing
  type (`System.Communication/DeployableWorkLoad`) only adds an inert entry: the default entries stay, because the map is
  merged onto them.
- Refusal: message **179** (below). The asset repository answers it on a `System.Communication` type with the GraphQL
  code `CommunicationManagementRequired` (asset-repo `docs/communication-write-guard.md`).

### Mode and configuration

Section `DataPermissions:DefaultWriters` of every host that embeds the engine (asset repository, MCP service, mesh
adapter, bot services). The data-permission resolver reads it once at start; a resolver that wraps another one must pass
`IDataPermissionResolver.DefaultWritePolicy` through.

| Key | Default | Meaning |
|-----|---------|---------|
| `Mode` | `AuditOnly` | `Off`: not evaluated. `AuditOnly`: the write passes and the would-be refusal is published. `Enforce`: refused. None of the three settings switches off or stages the three token-deciding entries: they are always `Enforce` |
| `Roles` | the four roles above | roles every type admits; a set list replaces the default |
| `RolesByModel:<model>` | the three model entries above | roles the types of a CK model admit in addition; a set map replaces the default |
| `RolesByType:<Model/Type>` | the six communication entries above | replacement writer set of a type and its derived types (key without versions; in an environment variable `Model_Type`, e.g. `DataPermissions__DefaultWriters__RolesByType__System.Communication_DeploymentSite__0=TenantManagement`); a set map is merged onto the defaults: an entry for a default type (any key spelling) replaces it, other entries are added, a default entry is never dropped by omission or by a misspelt type name (fail closed; stage or switch it off with `TypeRolesModeByType`, except the three token-deciding entries); an entry with an empty list admits no non-system writer |
| `TypeRolesMode` | `AuditOnly` | mode of the replacement writer sets: `Off` (the listed types fall back to the broad set), `AuditOnly`, `Enforce`; the three token-deciding entries stay `Enforce` |
| `TypeRolesModeByType:<Model/Type>` | none | mode of a single replacement entry, replacing `TypeRolesMode` for that entry only (a host arms one entry without the others; the asset repository uses it for its lower bound); ignored for the three token-deciding entries, which stay `Enforce` |

Environment variable form: `DataPermissions__DefaultWriters__Mode=Enforce`. Without configuration, and without a resolver,
the rule runs in AuditOnly, never Off.

**AuditOnly** publishes the audit event `DataPermissions.DefaultWriteViolation` through the aggregating audit sink (first
occurrence at once, then one summary per window; counted in `octo.datapermissions.audit.violations`). Metadata:
`SubjectId`, `ClientId`, `PrincipalKind`, `Roles`, `CkTypeId`, `Action` (the operation), `Path` (`write funnel`,
`filter write`, `bulk import`, `rt import`) and `WriteChannel`; never a token. Its log form (`AuditEvent.LogMessage`,
what the default `LoggingAuditEventSink` writes in hosts without the event repository) names the client id instead of
the subject (AB#10636). The audit event lands only in the tenant's event
repository and is lost where the tenant cannot store it (no `System.Notification/Event` type).

### Service log line (both modes)

Every violation is written as a warning to the service log, in **Enforce** (the write is refused) and in **AuditOnly**
(it passes): one line per type, operation and mode of each write call (a batch of 50 creates of one type is one line),
whether or not an audit sink is registered, on every path (`write funnel`, `filter write`, `bulk import`, `rt import`):

```
Default writer rule (Enforce, refused): client 'pipeline-client' (Client, roles: none) operation 'create' on
'System.Communication/HelmRepositoryConfiguration' in tenant 'acme' through the write funnel (channel none) without a
role of [CommunicationManagement, TenantManagement] (type writer set)
```

AuditOnly writes the same line with `(AuditOnly, not blocked)`, or `(AuditOnly, change set refused)` when an Enforce
violation of the same call refuses the whole change set (nothing was written). Structured fields: `Mode`, `Outcome`
(`refused`, `not blocked`, `change set refused`), `ClientId`, `PrincipalKind`, `Roles` (the caller's role names),
`Operation`, `CkTypeId`, `TenantId`, `Path`, `WriteChannel`, `WriterRoles`, `WriterSet` (`default` = broad writer set,
message 178; `type` = replacement writer set, message 179).

`CkTypeId` is the type's `RtCkId` text: model and type name, with an element version suffix (`-n`) only for an
element-versioned type of a `ckLanguage: 2` model; a classic type such as `HelmRepositoryConfiguration` has none.

`ClientId` is `RtSecurityContext.ClientId`: the token's `client_id` claim, set by the service that opens the session
(the asset repository, bot, mesh adapter, MCP service, AI service; the communication controller names the
caller the same way in its own lines) with `RtSecurityContext.WithClientId`; `none` when the service does not set it.
It is never taken from `SubjectId`: an on-behalf-of or impersonating token is rated principal kind `Client` but carries
the user's `sub` as its subject. The RT import path names the client the producer passed
(`ImportRtCommandRequest.InitiatedByClientId` -> `RtImportCallerContext.ClientId`); a job of an older producer names it
`none`. The import's other refusal lines (`Import into '...' rejected: ...`, blueprint lock, data permissions, generic
create, identity edges, `writeAccess`) name `client '<client id>'` as well, never the subject; the tenant's audit events
keep the subject for the tenant's own audit trail. So the line never carries a user's `sub` or name, a token, an entity
id or attribute values.

**One rule for caller names in log lines** (`RtLoggableCaller`, `Runtime.Contracts`). Every service uses it:

- `ClientIdFrom(ClaimsPrincipal)` reads only the claim named exactly `client_id` (ordinal; never `sub`, `azp` or a
  case variant), only from authenticated identities, and only when the token carries exactly one value;
  `ClientIdOrNull(string)` (behind `WithClientId`) keeps a value only when it is at most 128 characters of ASCII
  letters, digits and `. _ - : @ /`, otherwise the session carries none (the line says `none`).
- `ClientName(string)` renders the client id of a line by the same strict rule (`none` for a value that fails it,
  also when it reached a context without `WithClientId`), so every line of one call names the same client.
- `Name(string)` and `Roles(...)` render the role names and the write channel of the line: every
  character outside the same allow-list becomes `_` (control characters, quotes, blanks, line and paragraph separators
  U+2028/U+2029, bidi and other format characters), at most 128 characters per name, at most 20 role names followed
  by `+n more`. A role name or channel can therefore neither start a second line nor forge or reorder a field.

**Volume.** The line is written once per violated type, operation and mode of a write call (a batch of 50 creates of
one type is one line), not once per entity. There is no per-caller rate limit: a client that loops on a refused write
writes one line per call (known limitation; the decision counter below shows the rate without reading the
lines).

The line reaches the cluster's log store either way: in AuditOnly it is the survey of the principals that need a grant
before a cluster switches to Enforce, in Enforce it shows which callers and types are refused. The RT import in Enforce
additionally logs one summary line per refused file (`Import into '...' rejected: <n> write(s) ...`, with principal kind
and whether roles were passed, no subject).

### Decision counter

`octo.datapermissions.default_write.decisions` (meter `Meshmakers.Octo.DataPermissions`): one count per write the rule
refuses (`outcome` = `denied`) or would refuse (`would_deny`). Labels: `outcome`, `writer_set` (`default` or `type`),
`operation`, `path`, `principal_kind`; never tenant, subject, type or values. A cluster moves a mode to Enforce once
`would_deny` stays at zero for its legitimate callers (the survey log line names them).

### Runtime refusal by a replacement writer set (message 179)

`Write refused: the <operation> of entity '<rtId>' of type '<type>' needs one of the roles [<writerRoles>], the writer
set the host configures for this type (DataPermissions:DefaultWriters:RolesByType); the caller (principal '<kind>')
holds [<roles>]`. Same parameters as message 178; the RT import fails the whole file with it (`ExchangeException`).

### Runtime refusal (message 178)

`Write refused: the <operation> of entity '<rtId>' of type '<type>' needs a role that may write it. No enforced data
policy governs the type and the write came through no 'writeAccess' channel (a principal kind alone does not admit it),
so only the roles [..] may write it; the caller (principal '<kind>') holds [..]`

Parameters: `operation`, `rtId`, `ckTypeId`, `writerRoles`, `principalKind`, `roles`. The rule runs on the same paths
as the type write restriction (write funnel, filter writes, bulk import, user path of the RT import), right after it and
before the data-permission guard; it judges types only, so it reveals nothing about existence. An association change
is judged at **both** ends, like the type write restriction: the caller needs a writer role for the type of the origin
and for the type of the target (a `DashboardManagement`-only user cannot link a System.UI entity to an entity of another
model's ungoverned type). A refusal rejects the
whole change set; the RT import fails the whole file before the first write (`ExchangeException`, message 178), and
unknown caller roles count as none.

### Tests

`DefaultWriteGuardTests` (abuse cases per type and operation, unrelated roles, writer sets per model, inheritance,
`writeAccess` and channel writes, enforced and AuditOnly policies, system session, Off, message, options and host
configuration), `DefaultWriteRepositoryTests` (write funnel, delete, association, filter write, bulk import, AuditOnly
event, Off, unconfigured resolver), `ImportRtModelCommandDefaultWriteTests` (caller path YAML/JSON, unknown roles,
writer role, AuditOnly, system path, replacement writer set 179). Replacement writer sets:
`DefaultWriteTypeWriterSetTests` (every guarded type and operation for DataModelManagement and Development, base-type
writes reaching a derived guarded type, association ends, a type of another model, a derived entry cannot widen,
data-policy grants, staging modes, defaults, host configuration in both key forms) and
`DefaultWriteTypeWriterSetRepositoryTests` (write funnel, mesh-adapter pipeline identity, delete, association, filter
write, bulk import, AuditOnly, system session).

## Default reader rule (types without an enforced data policy)

A type that no **enforced** data policy targets used to be readable by every authenticated principal, also by a client
without any tenant role (AB#10501). The default reader rule closes that gap with the shape of the default writer rule:
a **non-system** caller reads entities of such a type only when it holds a role of the type's **reader set**:

| Roles | Types |
|-------|-------|
| `TenantManagement`, `Development`, `DataModelManagement`, `CommunicationManagement`, `TenantReader` | every type except `System.Identity` |
| `DashboardManagement`, `DashboardViewer` | in addition, types of `System.UI` |
| `BotManagement` | in addition, types of `System.Bot` |
| `ReportingManagement`, `ReportingViewer` | in addition, types of `System.Reporting` |
| `UserManagement`, `TenantManagement` | the types of `System.Identity` (replacement set) |
| `KnowledgeLinter` | exactly `System.Ai/KnowledgePage` and `System.Ai/KnowledgePageVersion` (per-type entries) |

A type admits the model roles of its own CK model **and of the models of its base types**. A role that an **AuditOnly**
data policy grants Read on the type admits the caller as well. A **replacement set** (by default `System.Identity`)
replaces the reader set of the model's types and of every type derived from them: only its roles read them, whatever the
broad set, the model roles or an AuditOnly grant (so `System.Identity` stays closed while its policy is still AuditOnly).
Why an explicit set and not "any role": the agent host client holds `AgentSessionReporter`; "any role" would let it read
every open type.

A **per-type entry** (`RolesByType`, AB#11295) admits further roles for exactly one type: not for the types derived from
it, and not where a replacement set applies (an entry on a `System.Identity` type admits nothing). It exists for service
accounts whose whole job is one or two types, where a model role would open every type of the model. The default has
one: the knowledge lint service account `knowledge-linter` of System.Ai.Knowledge holds the role `KnowledgeLinter`
(seeded and assigned by that blueprint) and reads the knowledge pages it checks (`knowledge_list_platform_updates`,
`knowledge_adopt_platform_updates`), and no other type; a System.Ai model role would also have opened the agent hosts and
session commands. The readers of the two types before (the broad set) are unchanged.

What stays as it was: types an enforced data policy targets are decided by the policy alone (its grants and owned-only
rules, also for roles outside the reader set); system sessions are never judged.

Sources: `RtDefaultReadPolicy`, `RtDefaultReadOptions`, `RtDefaultReadScope`, `RtDataSecurityQueryFilter`
(Runtime.Contracts/DataPermissions), `DataSecurityFilterFactory` (Runtime.Engine/Security); in engine-mongodb
`DataSecurityFilterRenderer`, `TenantRepository.CreateSecurityFilterAsync` and the deep-graph pruning.

### How reads are filtered

The rule is part of the read filter every non-system query gets, so it covers every path the filter serves: typed and
generic queries, reads by id (`GetRtEntitiesByIdAsync` and, since AB#11227, the point read `GetRtEntityByRtIdAsync`, see
below), counts, association targets and the association count criteria, indirect targets, deep
graphs, interface queries, number-range reports and the read filter of updates, replaces and deletes. Each row is judged
by its **stored** type id, never by the type the query named (a query of a readable base type returns no row of a derived
type the caller may not read, cf. AB#10489).

- A caller **outside** the broad reader set gets a default deny (`RtDataSecurityQueryFilter.DefaultDeny`): a row passes
  only when its type is one the caller may read (the open types its model roles or AuditOnly grants admit, plus what the
  enforced policies allow), or owned-only and owned by the caller. A row of a type unknown to the CK cache is denied.
- A caller **in** the broad reader set reads every open type except those of a replacement set it lacks a role of; those
  types join `ProtectedCkTypeIds`.
- A denied type yields 0 rows and no error, as an enforced data policy does.

The query result cache key carries the decision (`ComputeCacheSegment` adds the default deny), so a role-less caller
never shares an entry with a reader. The factory caches the reader scope per tenant, policy table, role set and whether
a subject is set (an owned-only grant admits only a caller with a subject) for 60 seconds.

### Point reads by id (AB#11227)

Until AB#11227 `IRuntimeRepository.GetRtEntityByRtIdAsync` (both overloads) read the document by its id alone, so any
caller who knew an id read the entity past enforced data policies and the default reader rule. engine-mongodb's
`TenantRepository` now applies the caller's read filter to both overloads, like every query: an entity the caller may
not read is returned as `null`, exactly as a missing id (no hint that it exists). In AuditOnly the entity is returned and
the would-deny read is published. System sessions, and callers without an enforced restriction, keep the plain id read
(archived entities included, as before). Callers that turn `null` into an error answer `NotFound` for a hidden entity.

Write checks must see the stored entity whatever the caller may read, so they never use the point read: the write
guard's stored-entity cache (`DataPermissionWriteGuard`) and the archive definition guard of the generic entity API
(`RuntimeRepositoryBase.EnsureArchiveDefinitionsUnchangedAsync`) read with `GetRawRtEntitiesByRtIdAsync`, the raw read
meant for write checks. Code that reads an entity on behalf of the platform, not of a caller, uses a system session.

### Paths outside the query filter (AB#11227)

Two read paths do not run through the per-row filter and judge the caller separately:

- **Watch subscriptions.** Change events bypass the read filter, so the caller is judged once, at subscribe time, by
  the session overloads `ITenantRepository.WatchRtEntitiesAsync(IOctoSession, …)` and
  `WatchToRtAssociationsAsync(IOctoSession, …)` (engine-mongodb). The caller must fully read the watched type and every
  type derived from it (an association: its origin and its target type); a type a policy grants only owned-only counts
  as not fully readable. Otherwise the subscription is refused with `ReadAccessDeniedException` (`DeniedCkTypeId`
  names the type); in AuditOnly it starts and the would-deny read is published as `DataPermissions.DefaultReadViolation`.
  A role removed later does not end a running subscription. The asset repository's `DataPermissionStreamGuard` applies
  the same judgement to the GraphQL `…Events` subscriptions and the stream-data reads (`FORBIDDEN`) before it opens the
  stream with the caller's session.
- **Autocomplete.** `ExtractAutoCompleteValuesAsync` applies the caller's read filter before it groups the attribute
  values, each row judged by its stored type: a caller without a reader role gets no value in Enforce.

Every subscription a caller requests uses the session overload. The overloads **without** a session stay for
system-owned watches.

**Known limitation: the mesh adapter's watch trigger.** `FromWatchRtEntity` (mesh adapter) subscribes through the
sessionless overload as a system-owned trigger: the read rule does not judge it. A pipeline is configured only by
principals with privileged roles (communication management), who read every open type anyway, so the trigger gives no
reader more than its configuring role already reads. Decided by the CPO for AB#11219 and tracked on S6; revisit when
pipelines can be configured by less privileged principals.

The services that open caller sessions (asset repository GraphQL, MCP read and aggregation tools, bot exports) pass the
caller's own roles unchanged and never a system session; their tests cover a role-less caller, an unrelated role and a
reader role for each path.

### Mode and configuration

Section `DataPermissions:DefaultReaders` of every host that embeds the engine. The read filter factory reads it once at
start; `IDataPermissionResolver.DefaultReadPolicy` overrides it when set (tests), and a wrapping resolver that does not pass
it through keeps the configured rule.

| Key | Default | Meaning |
|-----|---------|---------|
| `Mode` | `AuditOnly` | `Off`: not evaluated. `AuditOnly`: every row is returned and the would-deny read is published. `Enforce`: 0 rows. An undefined value is taken as `Enforce` (fail closed, one warning at start) |
| `Roles` | the five roles above | roles every type admits; a set list replaces the default |
| `RolesByModel:<model>` | the three model entries above | roles the types of a CK model admit in addition; a set map replaces the default |
| `ReplacementRolesByModel:<model>` | `System.Identity`: `UserManagement`, `TenantManagement` | replacement reader set of a model's types and their derived types; merged onto the default (an entry for a default model replaces it, other entries are added, a default entry is never dropped by omission); an entry with an empty list admits no non-system reader |
| `RolesByType:<Model/Type>` | `System.Ai/KnowledgePage`, `System.Ai/KnowledgePageVersion`: `KnowledgeLinter` | roles exactly one type admits in addition (not its derived types, never past a replacement set); key grammar of the writer rule's `RolesByType` (without versions; `Model_Type` in an environment variable); merged onto the default (an entry for a default type in any spelling replaces it, other entries are added); an entry with an empty list admits no further role; a key that is not `Model/Type` is not checked at start: the host starts, and the rule fails closed when it is first built - every read of the engine host then throws, which readiness probes do not show |

Environment variable form: `DataPermissions__DefaultReaders__Mode=Enforce`. Without configuration the rule runs in
AuditOnly, never Off. The octo-helm-core chart sets it per cluster with `dataPermissions.defaultReadMode` on the engine
hosts (AuditOnly by default, validated, with a per-service override; AB#11227).

**AuditOnly** returns every row and publishes the audit event `DataPermissions.DefaultReadViolation` when the queried type
or one of its derived types would be denied, and also for every type the query reaches beyond its root that would be
denied (direct association targets, the navigation targets of graph-by-type queries and counts and of graph-by-id
queries, every node of a deep graph, also when an enforced data policy prunes it; one event per type, `CkTypeId` names
that type; the exact list and the known gaps of the survey are in the engine-mongodb CHANGELOG), through the aggregating audit sink: the first occurrence per tenant,
subject, type and path at once, then one summary per window (`AuditEventAggregation:Window`, 15 minutes by default);
every occurrence is counted in `octo.datapermissions.audit.violations`. Metadata: `SubjectId`, `ClientId`,
`PrincipalKind`, `Roles`, `CkTypeId` (the queried type), `Action` and `Path` (`read` for a query, `update`, `replace`,
`delete` for the read filter of a write); never a token. Its log form (`AuditEvent.LogMessage`, what the
`LoggingAuditEventSink` writes) names the client id instead of the subject (AB#10636). This is the survey of role-less
readers before a cluster switches to Enforce.

### Tests

Engine `DefaultReadRuleByTypeTests` (AB#11295: the linter reads exactly the two knowledge types in Enforce and is no
would-deny reader of them in AuditOnly, reads no other System.Ai or domain type and no type derived from a listed one,
the same scope in another tenant, a principal without the role reads neither type, the readers before keep reading them,
an entry never widens a replacement set, defaults, merge, key grammar and host configuration). Engine `DefaultReadRuleTests` (role-less client, unrelated roles, every broad role, `UserManagement` only, model roles
and a derived type in another model, an AuditOnly grant including one on `System.Identity`, an enforced policy deciding
alone, system session, AuditOnly and Off without a filter, the cache segment, the scope cache keeping role sets and callers with and without a subject apart, host configuration,
defaults, undefined mode). engine-mongodb `DefaultReaderRuleTests` against MongoDB (typed, generic, by id, count, association targets and
deep graph: role-less client 0 rows, unrelated role 0 rows, reader and model role all rows, AuditOnly grant per type,
enforced policy alone, replacement set with an AuditOnly grant, AuditOnly returns all rows and publishes one aggregated
event per type without the subject in the log form, AuditOnly reports the reached types of association targets,
graph-by-type and graph-by-id navigation and deep graph (also pruned by an enforced policy), a count criterion counts
only readable targets, graph-by-type and graph-by-id navigation return no denied target, Off); the interface query (`GetRtEntitiesByInterfaceAsyncTests`) and the number-range gap
report (`NumberRangeGapReportTests`) under the default deny. engine-mongodb `DefaultReaderRuleSubscriptionTests`
(entity and association subscriptions and autocomplete: role-less client and unrelated role refused or no value, reader
role and system session subscribe and get every value, AuditOnly subscribes and reports). engine-mongodb
`DataPermissionByIdReadTests` (both point-read overloads: role-less client and unrelated role `null` in Enforce, also for a
missing id, reader role and system session read, AuditOnly reads and reports, an enforced policy decides with the default
rule Off and Enforce, the write guard still judges the stored entity). Engine `DataPermissionWriteGuardVisibilityTests`
(the guard reads the stored entity raw, never through the caller's filtered point read).
