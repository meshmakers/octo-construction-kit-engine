---
description: Blueprint user documentation: properties, seed data, variables, dependencies, updates, archives and rollups, tenant-owned data.
applies_to: src/Runtime.*/Blueprints/**, src/BlueprintManager/**, src/ConstructionKit.Engine/BlueprintCatalogs/**
---

# Blueprints

Blueprints are versioned, declarative bundles of Construction Kit models and runtime seed data that bootstrap a tenant — and continue to manage it. They are not a one-shot bootstrap mechanism: a blueprint can be updated, rolled back, uninstalled, depend on other blueprints, and ship migration scripts that transform tenant data when its own version moves forward.

## Properties

| Property             | Description                                                                                  |
|----------------------|----------------------------------------------------------------------------------------------|
| **Versioned**        | SemVer (`MyBlueprint-1.2.3`). Version ranges express compatibility, like CK models.          |
| **Dependency-aware** | A blueprint may depend on other blueprints, resolved transitively at install time.           |
| **Owner-tracked**    | Every seed entity is tagged with `rtBlueprintSource` and `rtBlueprintLocked`.                |
| **Updatable**        | Tenants are moved to newer versions via Safe / Merge / Full / Migration modes.               |
| **Multi-install**    | A tenant can host several blueprints concurrently. Refcounted, cascade-uninstall optional.   |

## Blueprint Structure

A blueprint is a directory containing a `blueprint.yaml`, optional seed data, and optional migration scripts:

```
MyBlueprint/
├── blueprint.yaml        # blueprintId: MyBlueprint-1.0.0
├── seed-data/
│   └── entities.yaml
└── migrations/
    └── from-1.0.0.yaml
```

A seed that has grown past what one file can carry may be split across several files and
folders — see [Splitting the seed across several files](#splitting-the-seed-across-several-files):

```
MyBlueprint/
├── blueprint.yaml        # seedDataPaths: [...]
└── seed-data/
    ├── configurations/base.yaml
    ├── data-flows/camt053.yaml
    ├── identity/roles.yaml
    └── master-data/accounts.yaml
```

The folder name carries only the blueprint **Name**; the version lives exclusively
in the manifest's `blueprintId`. Bumping the version is a manifest-only edit — no
folder rename required.

## Blueprint YAML Schema

```yaml
$schema: https://schemas.meshmakers.cloud/blueprint-meta.schema.json
blueprintId: InfrastructureStarter-1.0.0
description: Infrastructure management starter blueprint

# CK models loaded into the tenant when this blueprint is applied
ckModelDependencies:
  - System-[2.0,3.0)
  - Commerce-[1.0,2.0)

# Other blueprints required before this one (resolved transitively, topo-sorted)
blueprintDependencies:
  - BaseEntities-[1.0,)
  - SecurityModel-[2.0,)

# Optional path to seed data (relative to blueprint root)
seedDataPath: seed-data/entities.yaml

# ... or, for a seed split across several files (mutually exclusive in practice; both are
# loaded if both are given)
seedDataPaths:
  - seed-data/configurations/base.yaml
  - seed-data/data-flows/camt053.yaml
  - seed-data/identity/roles.yaml

# Optional preconditions — see "Blueprint Variables" below
requires:
  octo.environment: [staging, production]
  octo.isSystemTenant: "false"

# Optional: archives of the seed that stay Created on install/update
archiveActivation:
  exclude:
    - MyRollupWellKnownName
    - 6a0e000000000000000a0007

# Optional migrations from older versions of this blueprint
migrations:
  - fromVersion: "0.9.0"
    scriptPath: "migrations/from-0.9.0.yaml"
```

### Fields

| Field                   | Type     | Description                                                                |
|-------------------------|----------|----------------------------------------------------------------------------|
| `$schema`               | string   | Schema URI for validation                                                  |
| `blueprintId`           | string   | Unique ID with version (`Name-Major.Minor.Patch`)                          |
| `description`           | string   | Optional description                                                       |
| `ckModelDependencies`   | string[] | CK models with version ranges (auto-imported on apply)                     |
| `blueprintDependencies` | string[] | Other blueprints with version ranges (resolved transitively)               |
| `seedDataPath`          | string   | Optional path to seed-data file (runtime-model format)                     |
| `seedDataPaths`         | string[] | Optional list of seed-data files, merged into one model before import      |
| `requires`              | object   | Optional preconditions evaluated against the tenant variable context       |
| `migrations`            | array    | Optional list of migration scripts keyed by source version                 |
| `archiveActivation`     | object   | Optional; `exclude` lists archives (rtId or well-known name) of the seed that are not activated |

> Composition (`composedBlueprints`) was removed in favour of dependency-only resolution. The field is no longer accepted; the schema rejects manifests that still carry it.

## Blueprint Variables

Every blueprint apply runs against a **variable context** — a string→string dictionary
resolved per tenant by `IBlueprintVariableProvider`. Variables are referenced from seed
data and the manifest's `requires:` block using the same `${name}` syntax used by the CK
compiler and the mesh-adapter `PlaceholderReplaceNode`.

### Built-in variables

The default `IBlueprintVariableProvider` exposes the following `octo.*` keys. Services
can register a custom provider in DI to add their own keys (chart names, feature flags,
secret indirection) — the default registration uses `TryAddTransient`, so a service-side
`AddTransient<IBlueprintVariableProvider, MyProvider>()` before `AddRuntimeEngine()` wins.

| Variable               | Source                                                                              |
|------------------------|-------------------------------------------------------------------------------------|
| `octo.version`         | `OctoBlueprintVariablesOptions.OctoVersion` (helm sets via `.Chart.AppVersion`). Auto-trimmed to 3-segment SemVer — a 4-part input like `3.3.109.0` from `Build.BuildNumber` becomes `3.3.109` so Helm's strict chart-version validation accepts it. Pre-release / build-metadata suffixes are preserved (`3.3.109.0-test1` → `3.3.109-test1`). |
| `octo.environment`     | `OctoBlueprintVariablesOptions.Environment` — `dev` (default), `test`, `staging`, `production` |
| `octo.environmentMode` | Same value mapped to the matching `System/EnvironmentModes` CK-enum name (`Development`, `Testing`, `Staging`, `Production`). Unknown environments fall back to `Development` with a warning log — the blueprint apply still succeeds. |
| `octo.tenantId`        | The tenant currently being initialised                                              |
| `octo.systemTenantId`  | `OctoBlueprintVariablesOptions.SystemTenantId` (defaults to `OctoSystem`)           |
| `octo.isSystemTenant`  | `"true"` when `tenantId == octo.systemTenantId`, otherwise `"false"`                |

Options bind from the `Blueprints` configuration section. Helm / env-var override path:

```bash
OCTO_BLUEPRINTS__OCTOVERSION=3.5.2
OCTO_BLUEPRINTS__ENVIRONMENT=production
OCTO_BLUEPRINTS__SYSTEMTENANTID=OctoSystem
```

### Using variables in seed data

`${name}` placeholders are resolved in two locations:

- Every string-typed attribute `value` in `seed-data/entities.yaml`
- Every entity's `rtWellKnownName`

Non-string scalar values (numbers, booleans, enum values) are left untouched.
Unknown placeholders log a warning and are kept verbatim — so a typo is loud rather than
quietly writing an empty string to MongoDB. String list items and string members of records
and record arrays (at any depth) are resolved too. A placeholder that must survive the install
verbatim is escaped as `$${name}` (see "Keeping a runtime placeholder" below).

```yaml
# seed-data/entities.yaml
entities:
  - rtId: '670000000000000000000002'
    ckTypeId: System.Communication/Adapter
    rtWellKnownName: MeshAdapter
    attributes:
      - id: System.Communication/ChartName
        value: octo-adapter-eda
      - id: System.Communication/ChartVersion
        value: "${octo.version}"   # ← rolled forward by helm with every release
```

#### Keeping a runtime placeholder: `$${name}`

Some seed values carry placeholders that are resolved later at run time, not at install:
notification templates (`${count}`, `${name}`, resolved by the mesh-adapter
`NotificationDigest` node when the message is sent) or KPI formulas. Their names come from
arbitrary query columns, so they cannot be declared as blueprint variables. Write them with a
doubled `$`:

```yaml
- id: System.Notification/SubjectTemplate
  value: 'Failed EDA processes in ${octo.tenantId}: $${count}'
# stored: 'Failed EDA processes in <tenant>: ${count}' - the notification fills ${count} when it is sent
```

Rules (`BlueprintVariableInterpolator`):

- `$${…}` is written as the literal `${…}`, without a variable lookup and without a warning.
  The text between the braces is kept as written (`$${a->b}` → `${a->b}`); it may not contain
  `{` or `}`.
- The escape wins over a variable of the same name: `$${octo.tenantId}` stays `${octo.tenantId}`.
- Only a `$$` directly before `{` is an escape (`$$$${x}` → `$$${x}`, `$$5` stays `$$5`).
- It applies wherever variables are resolved: `rtWellKnownName`, string attributes, string
  lists and records / record arrays at any depth, and also when the tenant has no variables at all.
- An unescaped unknown `${name}` keeps the old behaviour: left unchanged, warning message 27
  ("Unknown blueprint variable"). A placeholder that is not a variable name (`${a->b}`) is left
  unchanged without a warning, as before.
- **Engine version:** an engine before this change stores `$${name}` verbatim. Use the escape in
  a blueprint only once every cluster that installs it runs an engine with that change (the first
  libs release after r3.5.75).

#### Empty-string sentinel for chart versions

A seeded attribute whose value is the empty string is a valid runtime value, not a
"missing" one. The Communication-controller workflow uses this deliberately for
`System.Communication/ChartVersion`: an empty value tells the Communication
Operator's `HelmRunner` to omit the `--version` argument entirely, so helm picks
the newest chart in the configured repository. Paired with `requires:` this lets
a single blueprint family ship two variants — one with `ChartVersion:
"${octo.version}"` for staging/production (matches the release-channel chart 1:1)
and one with `ChartVersion: ""` for dev/test (tracks the rolling dev-channel
chart, gets overwritten by the CD pipeline on every main-CI run). See
octo-communication-controller-services, section "Service-Managed Blueprints"
and "Empty ChartVersion" for the full contract.

### `requires:` preconditions

`requires:` gates whether the **root** blueprint of an apply call runs. Each key is a
variable name; the value is either a scalar shortcut or a YAML sequence of acceptable
values. The blueprint is applied only when every key resolves to a value present in its
allow-list; otherwise the apply is a successful no-op (no install row, no seed data, no
history entry) and `BlueprintApplicationResult.WasSkipped` is `true`.

```yaml
# Only apply to the system tenant in staging or production
requires:
  octo.isSystemTenant: "true"        # scalar — normalised to ["true"]
  octo.environment: [staging, production]
```

Semantics:

- A variable referenced by `requires:` but missing from the context fails the check
  (fail-closed — better than a silently misapplied blueprint).
- An empty allow-list (`requires: { octo.environment: [] }`) cannot match anything and
  fails — usually a typo, surfaced loudly.
- Matching is case-sensitive (`StringComparer.Ordinal`). Normalise casing in the manifest.
- `requires:` is evaluated only on the explicitly-requested root blueprint, not on
  transitive dependencies — a dep that ships seed data is presumed to be required by
  every consumer. Split blueprints if you need finer-grained gating.

### Pattern: collapse "two-blueprints" into one with `requires:`

Before `requires:`, a service that wanted to seed different data for the system tenant
versus other tenants had to ship two blueprints and branch in code. With `requires:`,
both blueprints are still shipped, both are auto-applied, and each filters itself:

```yaml
# System.UI.SystemCockpit-1.0.0/blueprint.yaml
requires:
  octo.isSystemTenant: "true"

# System.UI.TenantCockpit-1.0.0/blueprint.yaml
requires:
  octo.isSystemTenant: "false"
```

The service-side `DefaultConfigurationCreatorService` then becomes a single loop that
applies every embedded blueprint — the `requires:` block decides which one matches.

## Version Ranges

Both `ckModelDependencies` and `blueprintDependencies` use the same range syntax as CK models:

| Format          | Meaning                      |
|-----------------|------------------------------|
| `1.0.0`         | Exact version                |
| `[1.0.0,)`      | Version 1.0.0 or higher      |
| `[1.0.0,2.0.0)` | Version >= 1.0.0 and < 2.0.0 |
| `(1.0.0,2.0.0]` | Version > 1.0.0 and <= 2.0.0 |
| `[1.5.0]`       | Exactly version 1.5.0        |

A `blueprintDependencies` range resolves to the **highest catalog version that satisfies it across
all readable catalogs** (catalog order only breaks ties). On apply, the range floor is a minimum,
never a target: a dependency the tenant already runs in a newer version that still satisfies every
declared range is kept untouched (no seed re-import, no installation-row change, also with
`--force`, which only applies to the root). A newer installed version outside a declared range fails
the apply instead of downgrading it.

The same rule holds for a `ckModelDependencies` range, **for classic (exact-pinned) and range-retaining
CK models alike** (it is about the declared range, not about how a model was compiled). The floor
of the range is a minimum, never a target:

| The tenant runs the model in … | The apply … |
|--------------------------------|-------------|
| a version **inside** the range (at or above the floor, e.g. System 2.6.0 against `[2.4,3.0)`) | keeps it: no import, no seed re-import, no installation-row change, also with `--force` |
| a version **below the floor** | installs the floor version (service-managed models: the version the services ship) |
| a version **outside the range** above its upper bound (e.g. System 3.0.0 against `[2.4,3.0)`) | **fails before anything is installed**; the message names the blueprint, the model, the installed version and the range, and nothing is downgraded or half-installed |
| no version | installs the floor version as before |

The first install (`ApplyBlueprintAsync`) and the update (`ApplyUpdateAsync`) check the ranges the same way
(`BlueprintService.AddOutOfRangeInstalledCkModelErrorsAsync`, message 53), before any CK model of the
blueprint is installed. Tests: `BlueprintServiceCkDependencyRangeTests` (engine, unit) and
`BlueprintCkDependencyRangeIntegrationTests` (engine-mongodb, real MongoDB; `RrBase` range-retaining and
`ClassicBase` exact-pinned side by side, first install and update).

**Several blueprints declaring the same model (AB#11123).** An apply installs the root together with the
blueprints it depends on. When more than one of them declares the same CK model, the apply works with the
**intersection** of the declared ranges: the highest floor and the lowest ceiling, whatever the install order
(`CkModelDependencyAggregator`). Example: EnergyCommunity.Base declares `Basic.Energy-[2.0,3.0)`,
EnergyCommunity.EdaIntegration `Basic.Energy-[2.2,3.0)`; installing EdaIntegration on a tenant that runs
Basic.Energy 2.0.0 lifts it to 2.2.0 (row "below the floor" above). Ranges of one model that do not overlap
(e.g. `[1.0,2.0)` and `[2.2,3.0)`) fail the apply **before anything is installed** with error 76, which names
the model and every declared range with its blueprint. Blueprints the tenant already runs in a newer version
(kept dependencies, see above) do not take part. Tests: `CkModelDependencyAggregatorTests` and
`BlueprintServiceCkDependencyAggregationTests` (engine, unit).

## Application Flow

```
ApplyBlueprintAsync(tenantId, blueprintId, force)
│
├── 1. Resolve transitive blueprint dependency closure (topo-sorted)
│
├── 1c. Keep dependencies already installed in a newer in-range version
│       (newer but out of range → fail, never downgrade)
│
├── 1b. Resolve variable context via IBlueprintVariableProvider
│       Evaluate root blueprint's `requires:` against the context
│       → mismatch → BlueprintApplicationResult.Skipped (success no-op)
│
├── 2. Conflict-check (CK versions, entity ownership, rtId collisions)
│       → BlueprintApplicationResult.Conflicts; abort on hard conflicts
│
├── 3. For each blueprint in topo order:
│       ├── Idempotency: already installed in same version → no-op
│       │                 already installed, --force → ReApply (upsert)
│       │                 already installed, different version → Update path
│       ├── Import CK model dependencies (auto-resolve via ICkModelUpgradeService)
│       ├── Load seed data, interpolate ${variable} placeholders
│       ├── Apply seed data via IImportRtModelCommand (Upsert)
│       ├── Tag entities with rtBlueprintSource / rtBlueprintLocked / rtBlueprintAppliedAt
│       ├── Persist BlueprintInstallation
│       └── Publish BlueprintApplied event
│
└── 4. Append history entry, return result
```

The `BlueprintApplied` notification (and `BlueprintUpdated` after an update) carries `CkModelDependencies`: the distinct
names of the CK models the blueprint and the blueprints resolved for it depend on (update: the target version), sorted
ordinally. Services use it to enable the capability a blueprint needs, e.g. the Communication Controller for
`System.Communication` and the AI service for `System.Ai`. A notification without it (`null`) comes from code
built against an older engine.

```
ApplyUpdateAsync(tenantId, targetVersion, updateMode, options)
│
├── 1. Resolve the current version *of this blueprint* (by name), preview the update
│
├── 2. Conflict gate → abort unless pre-resolved or ContinueOnError
│       DryRun → return preview counts, write nothing
│
├── 3. Install new CK model dependencies, run CK model migrations
│
├── 4. Apply the diff (Safe / Merge / Full) or execute the migration script
│
├── 5. Upsert the BlueprintInstallation row onto the target version
│       → failure here fails the update; no history entry is written
│
└── 6. Append history entry, publish BlueprintUpdated event, return result
```

## Entity Source Tracking

Every seed entity is stamped with three system attributes when applied:

| Attribute              | Type     | Description                                                                       |
|------------------------|----------|-----------------------------------------------------------------------------------|
| `rtBlueprintSource`    | string   | Owning blueprint, full id (`Infrastructure-1.0.0`). Exactly one owner per entity. |
| `rtBlueprintLocked`    | bool     | `true` = managed by blueprint, updates will overwrite; `false` = user-released.   |
| `rtBlueprintAppliedAt` | DateTime | UTC timestamp of the most recent apply/update touching this entity.               |

A blueprint that ships an entity but wants to leave it user-editable from day one can set `rtBlueprintLocked: false` in its seed data. Such an entity is **tenant-owned**, see the next section.

## Product-owned and tenant-owned seed entities

The `rtBlueprintLocked` flag **in the seed** says who owns an entity once it exists on the tenant:

| Seed says                        | Owner    | First install            | Update, tenant holds it                               | Update, tenant lacks it                                      |
|----------------------------------|----------|--------------------------|-------------------------------------------------------|--------------------------------------------------------------|
| flag absent or `true` (default)  | product  | created                  | renewed from the seed (Merge/Full)                    | created again (a deleted entity comes back)                  |
| `rtBlueprintLocked: false`       | tenant   | created with seed values | **unedited**: receives the new seed content; **edited**: not touched, no conflict (only the stamp is moved) | created only if it is new; **stays deleted** if the previous version's seed already had its key |

Rules for a tenant-owned seed entity (`UpdateBlueprint` in `Merge` and `Full` mode, and `Safe` for the creation part):

- **Created once.** On the first install, and when a later version of the seed brings a key the previously installed version did not have, it is created with the seed values.
- **Updated only while the tenant has not edited it.** If the tenant holds it, the update compares three contents: the target seed, the seed of the previously installed version (read from the catalog, the same seed the deleted-check uses) and the tenant entity. The comparison is the one the update preview uses for product-owned entities (CK defaults for omitted attributes, values in import shape, the `rtBlueprint*` stamp, `Secret` attributes and attributes the upsert preserves - `RuntimeState`, `TenantOwned` - are not content).
  - The tenant entity already equals the target seed, or the target seed equals the previous seed: nothing to write.
  - **Unedited** - the tenant entity equals what the previous seed wrote, and its `rtBlueprintSource` names this blueprint: the update writes the target seed (the entity stays tenant-owned, `rtBlueprintLocked: false`; `rtBlueprintSource` and `rtBlueprintAppliedAt` move to the target version). Listed in `TenantOwnedRefreshed`, counted in `EntitiesUpdated`, and shown with its attribute changes in the preview's `Changes`. Not in `Safe` mode (which only adds).
  - **Edited** - any other case, including a previous seed that cannot be read, a key the previous seed did not have, an entity of another blueprint, or a CK type that is not cached: none of its attribute values is written. Listed in `TenantOwnedSkipped` and, when the target seed differs from the tenant content, also in `TenantOwnedUpdateAvailable`. The update only moves the blueprint stamp: `rtBlueprintLocked` is set to `false`, `rtBlueprintSource` and `rtBlueprintAppliedAt` are refreshed (not in `Safe` mode, and not for an entity another blueprint or the user owns by `rtBlueprintSource`). No `UserModified` conflict is raised, so the entity does not block the update.
  - **Limits of the comparison.** "Unedited" is the result of the comparison, not the edit history: changed `TenantOwned`, `RuntimeState` or `Secret` attributes, or an edit reverted to the installed seed, still count as unedited (the preserved attributes keep their values). A tenant entity found only by its well-known name under another `rtId` is never refreshed (the import upserts by `rtId` and would create a second entity). A tenant entity with the seed's `rtId` but another well-known name (renamed by the tenant) counts as edited. Associations are not compared: an entity whose target seed declares associations is never refreshed automatically (the import would write the seed's associations over the tenant's), it is listed in `TenantOwnedUpdateAvailable` instead when its attributes changed; a change of the seed's associations alone is neither applied nor reported. The previous seed is rendered with the tenant's *current* blueprint variables; if a variable changed since the install, the stored content no longer equals that baseline and the entity counts as edited (kept). A CK default that changed while both seeds omit the attribute is no seed change (nothing is written).
  - **Blanking.** A refresh runs through the blanking guard like a locked entity: an attribute the new seed would blank is listed in `BlankedAttributes`, kept unless confirmed (`AllowBlanking` / `ConfirmedBlankings`) in the same update, and its values appear only as summaries in `Changes`. After the update the previous and the target seed are the same, so a blank that was not confirmed is not offered again.
  - **A report of the run.** `TenantOwnedUpdateAvailable` is not stored: applying the same version again lists nothing, although the edit is still there.
  - **No marker on the entity.** The baseline of "unedited" (the *seed content hash* considered earlier) is the previous seed itself, not a value stored on the entity, so no System CK attribute is needed and entities seeded before the rule change follow the same rule: they are unedited exactly when their content equals the previous seed, and after one refresh they equal the new seed. Re-applying the same version is a no-op (target and previous seed are the same).
  - **Versioned content** (for example knowledge pages): ship each content version as its own seed entity with a new key and let the page refer to its current version through an attribute that belongs to the page content. An unedited page then points to the new version; an edited page keeps its reference while the new version entity is created (new key) and is not referenced - a later check can report it from there.
- **Removed by an uninstall while the tenant has not edited it.** `UninstallBlueprint` compares the tenant entity with the seed of the installed version, with the comparison of the update rule above plus the `TenantOwned` attributes (no stored hash): an unedited entity is erased, an edited one is kept and listed in `TenantOwnedKept` with the reason `Edited`; an unedited one that an entity staying in the tenant references is kept with the reason `Referenced`. Details in [Uninstall](#uninstall).
- **Never re-created after a delete.** If the tenant lacks it and the seed of the previously installed version (read from the catalog) contains the same key (`rtWellKnownName`, else `rtId`) with the same CK type, the tenant deleted it and it stays deleted. If that previous seed cannot be read from the catalog, the update does **not** create the absent tenant-owned entities and returns a warning, because it cannot tell a deleted entity from a new one.
- **The seed decides, not the tenant's stamp.** A tenant that still carries the stamp `rtBlueprintLocked: true` from an earlier version is handled as tenant-owned from the first update whose seed declares the entity unlocked; its edits are kept. The key counts as "contained in the previous seed" whatever flag the previous seed gave it, so an entity that was product-owned and is handed over to the tenant stays deleted if the tenant had deleted it.
- **Reported.** `PreviewUpdateAsync` lists them in `TenantOwnedSkipped`, `TenantOwnedUpdateAvailable` (a subset of `TenantOwnedSkipped`), `TenantOwnedRefreshed` and `TenantOwnedStaysDeleted`; the apply result carries the same four lists (skipped and stays-deleted counted in `EntitiesSkipped`, refreshed in `EntitiesUpdated`). A forced re-apply or an install over another version applies the same rule and reports the groups as messages of the `OperationResult`.
- **A forced re-apply (`InstallBlueprint --force`) and an install over another version** follow the same rules (the "previous version" is the version recorded on the tenant; for a forced re-apply of the same version that is the version itself, so a deleted tenant-owned entity stays deleted).
- **Not covered: `ImportRt -r`** (and any plain RT import). It is not blueprint-aware, ignores `rtBlueprintLocked` and overwrites by `rtId`; use `UpdateBlueprint` / `InstallBlueprint` to apply a blueprint seed.
- Associations declared on a tenant-owned seed entity that is skipped are not applied either; an association from another seed entity to a tenant-owned entity the tenant deleted is dropped as dangling.
- The reverse flip (seed locks an entity that the tenant copy carries as unlocked) is unchanged: the unlocked tenant copy raises a `UserModified` conflict.

Effect on existing unlocked seed entities: earlier an update that found such an entity on the tenant raised a `UserModified` conflict, and `ApplyUpdateAsync` refused the whole update unless `ContinueOnError` or a per-entity resolution was given. Such an entity is now **skipped** and does not block the update. Example: the unlocked FamilyOs entities went from "blocks the update" to "skipped".

### Read-only for users: `ProtectBlueprintLocked`

By default `rtBlueprintLocked` only steers blueprint updates; users can still edit or delete a locked entity. A
`System.Identity/DataPolicy` can opt a CK type in to enforcement at the engine write guard
(`DataPermissionWriteGuard`, so every GraphQL mutation and REST write is covered):

- Policy attribute `ProtectBlueprintLocked` (Boolean, default `false`; an older System.Identity without the attribute
  reads as `false`). It is a **restriction, not a grant**: it applies whatever other policies grant, and derived types
  of the policy's target types inherit it.
- For a non-system caller, updating, replacing or deleting an entity of an opted-in type whose **stored**
  `rtBlueprintLocked` is `true` is refused for the whole change set (atomically) with message number **6384**
  (`RtBlueprintLockProtectionNames.ForbiddenMessageNumber`; text carries the type, rtId and "locked by blueprint").
  Entities with `rtBlueprintLocked` `false` or absent stay editable; reads are never affected.
- On opted-in types users may not set `rtBlueprintLocked`, `rtBlueprintSource` or `rtBlueprintAppliedAt` on insert, nor
  change them on update or replace (a form round trip with unchanged values passes). Other types are unchanged.
- The policy's own enforcement mode applies: `Enforce` refuses; `AuditOnly` lets the change through and publishes one
  `DataPermissions.BlueprintLockViolation` audit event per type and change set. If an `Enforce` and an `AuditOnly`
  policy opt in the same type, `Enforce` wins.
- Cost: nothing for types that are not opted in. For an opted-in type the guard reads the stored state of all
  non-insert items in **one** batched read by rtId (on a system session, so the caller's own read filter cannot hide a
  locked entity).
- Callers running as system are exempt: blueprint install, `UpdateBlueprint` (Safe/Merge/Full, forced re-apply),
  blueprint migrations and the CK model migration/upgrade services all open their session with
  `GetSessionAsync()` (system context). `ImportRt` is covered separately, see
  [ImportRt on opted-in types](#importrt-on-opted-in-types).
- **ServiceAccount pipelines (finding).** A mesh-adapter node with `Identity: ServiceAccount` does *not* run as
  the system context: `PipelineIdentityResolver.ResolveServiceAccountAsync` opens the session as
  `RtSecurityContext.ForUser(<service account subject>, <its roles>)`. Only `IsSystem` sessions bypass the guard, so a
  configured service account is **guarded like a user** and cannot change a locked entity of an opted-in type (no
  exemption in v1). Pipelines run as the system context only when the node sets `Identity: System`, when the pipeline
  has no service account configured at all (legacy tenants), or when the host builds the context by hand. A
  pipeline that must write product-owned locked entities has to use `Identity: System`.
- Out of scope in v1: associations of locked entities.
- Put the opted-in policies in a policy group of their own, one per opted-in type; do not set the flag on shared
  master-data policies.

### ImportRt on opted-in types

`POST Models/ImportRt` hands the uploaded file to a bus command, so the caller identity does not reach the
engine's write guard, and the import itself runs on a system session (replace semantics, `RtCreatedBy` round trip, the
preserve pass and the grants stay exactly as they were). The route therefore passes the initiating caller along
(`ImportRtCommandRequest.InitiatedBySubjectId`) and the consumer calls `IImportRtModelCommand.ImportAsCallerAsync` with
`RtImportCallerContext.UserInitiated(subject)`. Only that call enforces; blueprint install/update, forced re-apply and
CK migrations call the command without it and are unchanged. A request without a subject (an older producer) is
enforced as well, never treated as system; the controller rejects an unauthenticated caller outright.

For CK types opted in with `ProtectBlueprintLocked` (same classification, lock predicate and message as the write
guard - one code path):

- **Preflight over the whole file before any write** (`Upsert`; an `Insert` cannot overwrite an existing entity anyway).
  If any rtId of the file exists with a stored `rtBlueprintLocked = true`, the whole import fails atomically with the
  6384 error and the job result lists **every** offending `ckTypeId@rtId`. JSON files are read once to collect the
  ids before the bulks are imported.
- `AuditOnly` policy: the import proceeds and one `DataPermissions.BlueprintLockViolation` audit event is published per
  type.
- **Round trip between tenants:** `ExportRt` output may carry `rtBlueprintLocked`, `rtBlueprintSource` and
  `rtBlueprintAppliedAt`. On import into an opted-in type these three are stripped from the incoming entities instead
  of rejecting the file: new entities become tenant-owned (unlocked, no blueprint source), existing entities keep
  their stored values. The number of stripped values is reported as a warning (log and the audit event
  `RtImport.BlueprintAttributesStripped`; `IImportRtModelCommand.BlueprintLockSummary`).
- Unlocked or absent flags, types that are not opted in, and `ImportRt -r` on them behave as before.
- Cost: a tenant without any `ProtectBlueprintLocked` policy pays nothing (the cached policy table is the only
  lookup). Otherwise one batched read by rtId per opted-in type that occurs in the file, shared with the preserve pass.
- Request contract: `InitiatedBySubjectId` is an optional additive field; an old consumer ignores it (no protection,
  no break).

## Validating a blueprint draft

One validator judges a blueprint draft everywhere: `IBlueprintDraftValidator` in
`Meshmakers.Octo.ConstructionKit.Engine` (`BlueprintCatalogs/`). It reads the draft through an `IBlueprintFileSource`
(`DirectoryBlueprintFileSource` for octo-bpm, `InMemoryBlueprintFileSource` for an uploaded zip or inline files,
`CatalogBlueprintFileSource` for a catalog blueprint) and writes nothing. Users:

- `octo-bpm validate`, `pack` and `publish` (offline by default; `--ck-catalogs all` or `--ck-catalogs <name>,<name>`
  adds the CK dependency-range check; a draft with an error ends each of them with a non-zero exit code and
  `publish` publishes nothing),
- the asset repository: `POST {tenantId}/v1/blueprints/validate` (a zip of the blueprint folder or a single
  `blueprint.yaml`; CK ranges checked against the CK model catalogs the tenant reads), `IBlueprintService.ValidateBlueprintAsync`
  and the install path (`ApplyBlueprintAsync`),
- the MCP tool `validate_blueprint` (through the endpoint).

Every finding carries a stable code of the construction kit message catalog; tools branch on the code and its
parameters, never on the text. The texts of the former octo-bpm messages are unchanged.

| Code | Level | Finding | Blocks install |
|------|-------|---------|----------------|
| 149 | Error | `blueprint.yaml` not found | yes |
| 150 | Error | `blueprint.yaml` cannot be parsed, or is outside the [bounds for YAML](ck-schema-and-json-serialization.md#reading-yaml-within-bounds) | yes |
| 151 | Error | blueprint id missing | yes |
| 152 | Warning | the single seed file is missing | - |
| 153 | Error | one of several declared seed files is missing | yes |
| 154 | Warning | both `seedDataPath` and `seedDataPaths` declared | - |
| 155 | Error | a seed file cannot be parsed, or is outside the bounds for YAML | yes |
| 156 | Warning | duplicate entity (CK type + rtId) in one seed file | - |
| 157 | Error | duplicate entity across seed files | warning |
| 158 | Warning | YAML file under `seed-data/` not referenced | - |
| 159 | Warning | rtId reused under another CK type | - |
| 160 | Error | seed sets a Secret attribute | warning |
| 161 | Warning | Secret lint could not resolve a CK model | - |
| 162 | Error | CK model dependency without a name (empty, or starting with the version: `-[1.0,2.0)`) | yes |
| 163 | Error | CK dependency range resolves in none of the CK model catalogs (parameter `modelId`) | warning |
| 164 | Error | CK dependency range without a minimum version | yes |
| 165 | Info | CK dependency ranges not checked (no catalogs given) | - |
| 166 | Warning | a CK dependency could not be checked (catalog unreachable) | - |
| 167 | Error | the draft (zip) cannot be read: invalid, too large, unsafe path | - |

**Install path.** `ApplyBlueprintAsync` runs the validator over the root blueprint before anything is installed.
Only the codes marked *yes* (`BlueprintDraftValidationCodes.InstallBlockingCodes`) refuse the install - each of them
makes the install fail anyway, now earlier and with a code. Every other error is reported as a warning in the install
result, so a blueprint that installed before still installs. 163 is a warning there because the install step can still
take a model from a service-managed descriptor or keep the one the tenant runs. 167 (the manifest cannot be read) is
not install-blocking either: it becomes a warning and the validator skips its other checks, while the later install
steps still refuse a draft they cannot read. The update path (`ApplyUpdateAsync`) and the dependency blueprints of the
root are not run through the validator; they fail later in the existing install steps, as before.

## Seed Data Format

Seed data is a runtime-model YAML file. The blueprint engine stamps the source attributes during import; you do not write them yourself.

```yaml
$schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
dependencies:
  - System-2.0.0
entities:
  - rtId: 507f1f77bcf86cd799439011
    ckTypeId: System/Entity
    rtWellKnownName: InitialEntity
    attributes:
      - id: System/Name
        value: My Initial Entity
      - id: System/Description
        value: Created by blueprint
```

Seed data is applied with **upsert** strategy: existing entities (matched by `rtId`) are updated; new ones are inserted.

### Splitting the seed across several files

One `entities.yaml` becomes unreadable long before a rich blueprint is finished — data flows,
pipelines, configurations, identity roles and master data all end up interleaved in a file where
no diff is reviewable and no feature has an owner. `seedDataPaths` replaces the single
`seedDataPath` with a list, so the seed can be organised by feature:

```yaml
seedDataPaths:
  - seed-data/configurations/base.yaml
  - seed-data/identity/roles.yaml
  - seed-data/data-flows/camt053.yaml       # one pipeline + its data flow per file
  - seed-data/data-flows/weclapp-sync.yaml
  - seed-data/master-data/accounts.yaml
```

Each file is a complete runtime-model document with its own `$schema` and `dependencies`; the
engine loads all of them, unions their `dependencies`, concatenates their `entities` and imports
the result as **one** model. What follows from that:

- **Order does not matter.** The merged import writes every entity before any association, so an
  association in the first file may reference an entity declared in the last one. The list order
  only fixes which file is named first when a duplicate `rtId` is reported.
- **Duplicate entities across files are rejected.** Identity here is the CK type *plus* the
  `rtId`, not the `rtId` alone — entities live in a collection per CK type and associations carry
  the target type next to the target id, so the same id under two types is legal (and occurs in
  shipped blueprints). `octo-bpm validate` warns about that reuse because it makes association
  targets easy to get wrong. A duplicate inside a single file keeps its previous behaviour
  (reported by the importer).
- **A missing file is an error**, not a warning, as soon as more than one file is declared:
  importing the rest would leave the tenant partially seeded and still report success. The
  single-file form keeps its historic warning.
- **`octo-bpm validate` warns about YAML files under `seed-data/` that no path references** —
  forgetting to add a newly created file to the list is the one failure mode this form
  introduces, and it would otherwise pass as a silently smaller install.
- **Backwards compatible.** `seedDataPath` keeps working unchanged. If a manifest sets both, the
  single path is loaded first and the list follows (and `octo-bpm validate` warns).

There is no directory or glob form: blueprints are served to the runtime over GitHub Pages, which
offers no directory listing, so the set of files has to be written down in the manifest that is
fetched anyway.

### Associations to entities the tenant does not hold yet (AB#9651)

An association of the seed whose target (or origin) exists neither in the seed nor in the tenant cannot be written: the
import drops such dangling edges (AB#5005) and logs `Skipped <n> association edge(s)`. For a blueprint seed the engine
keeps them and writes them later instead of losing them:

- **Kept.** After the seed import the dropped edges are stored in the tenant (one `System/TenantConfiguration` entity with
  the well-known name `Octo.Blueprints.DeferredSeedAssociations`, JSON with blueprint, role, origin and target). The
  install or update reports them as a **warning** (message 73, `<n> association edge(s) of the seed point at entities the
  tenant does not hold yet; they are kept ...`, with a sample).
- **Written later.** Every later blueprint seed import of the tenant, in whichever service it runs, writes the kept edges
  whose two ends exist now (upsert, message 74 `Wrote <n> deferred association edge(s) ...`) and removes them from the
  store. The typical case: a blueprint whose pipelines point at the Mesh Adapter (`System.Communication/Adapter`
  `670000000000000000000002`) is installed into a tenant without Communication. The platform enables Communication after
  the install (AB#9578); the Communication Controller then applies its service-managed `System.Communication` blueprint,
  whose seed brings the Mesh Adapter, and that apply writes the `Executes` edges of the pipelines. The same happens when
  Communication is enabled by hand later, and after a restart (the store is in the tenant database).
- **Never over the tenant's choice.** An edge of a to-one role is not written when its origin is linked to another
  target meanwhile; it is given up and reported (message 75). When the multiplicity of the role cannot be resolved (the
  CK cache does not know the origin type or the role, e.g. after a model upgrade; roles are compared without versions)
  the edge is treated like a to-one role (fail closed). An edge whose blueprint is no longer installed is given up as
  well (after 15 minutes, because the installation row is written after the seed), and an uninstall forgets the edges
  of its blueprint at once.
- **Only what the current seed declares.** When a later apply or update of the same blueprint (any version) imports the
  origin of a kept edge again and does not drop that edge again, the edge is forgotten: the seed wrote it or no longer
  declares it. So an edge a previous version declared is never written after an update removed it.
- **Not kept**, still reported as a warning: edges that carry attribute values. Edges of an identity association role
  (`IdentityOwnedWrites`; only the identity service writes them) never get this far: the apply is refused before the
  import (next section). A deferred edge is written only when both ends exist with the recorded CK types; an entry naming
  an identity role is never written.
- At most 1000 edges are kept per tenant; further ones are reported and dropped. A failure to keep or write them is a
  warning and never fails the blueprint operation. An entry of the store that cannot be read (missing field, blueprint
  id that does not parse) is dropped and reported (message 75) instead of blocking every later pass.
- **Concurrent passes.** Reading the store, writing the edges and saving the store run in one transaction of the tenant
  database. When two services apply a seed in the same tenant at once, the write conflict aborts one pass, which runs
  again on the fresh state (three attempts). Two passes that both found no store each insert one; the next pass reads
  every entity with the well-known name, merges them and keeps one.
- **Update results.** An update reports kept edges as a warning; it has no list for information messages, so the edges
  an update writes (message 74) appear only in the log ("Wrote <n> deferred seed association edge(s) ...").

Residual risk: the store is as trustworthy as every other `System/TenantConfiguration` entity (the capability flags of
the services live there too). A caller who can write that type could add edges that a later seed import writes on the
system path; identity roles are refused at write time, and such a caller could flip the capability flags as well.

Code: `Runtime.Engine/Blueprints/DeferredSeedAssociations.cs`, `IImportRtModelCommand.SkippedAssociations`. Tests:
`DeferredSeedAssociationsTests`, `BlueprintServiceDeferredSeedEdgesTests`; against MongoDB:
engine-mongodb `BlueprintDeferredSeedAssociationIntegrationTests`.

### Identity edges are never dropped

An edge of an identity association role (`IdentityOwnedWrites`: `AssignedRole`, `GroupMember`, `ChildGroup`, `MayActAs`,
`GrantsPermission`) is not deferred (only the identity service and seeds write them), so dropping one left, for example, a
client without its roles while the apply reported success. `BlueprintIdentityEdgeGuard.FindMissingTargetsAsync`
(Runtime.Engine/Blueprints) runs before the import of a seed (install, `--force`, dependency install) and of an update
diff, next to `BlueprintGenericCreateGuard`: every identity edge whose target is neither an entity of the seed (or diff)
nor stored in the tenant refuses the apply with message 175 (`Blueprint apply refused: the identity association ...`,
one per edge, naming role, origin and target); nothing of that blueprint is written and it is not recorded as installed.
An update returns the same text as `OCTO-CK175: <text>` in `BlueprintUpdateResult.Errors`. Targets of the seed cost no
read; the others are read in one query per target type. Edges of other roles keep the deferral above.

Typical cause: a blueprint that assigns roles seeded by `System.Identity.Bootstrap` is applied to a tenant the identity
service has not set up yet. Create the tenant first and apply the blueprint once the bootstrap is installed (asset-repo's
tenant create with a blueprint does this). Tests: `BlueprintIdentityEdgeGuardTests`.

## Update Modes

| Mode        | Behaviour                                                                                                    |
|-------------|--------------------------------------------------------------------------------------------------------------|
| `Safe`      | Add new entities only. Existing entities are left alone, even if locked.                                     |
| `Merge`     | Add new + upsert locked entities. Tenant-owned seed entities (`rtBlueprintLocked: false` in the seed) are skipped without a conflict; an unlocked tenant copy of a product-owned seed entity raises a `UserModified` conflict (default: skip). |
| `Full`      | Like Merge, plus delete entities that exist in the tenant but no longer in the seed. Unlocked → conflict.    |
| `Migration` | Execute the migration script from the installed version to the target. Required for any non-additive change. Fails the update when the target ships no script for the installed version (see below). |

### What an update does with each entity

The seed and the tenant are compared by identity. A seed entity and a stored entity are **the same entity** when

1. they have the same `rtId` in the same collection (a type and its derived types share one), whatever the name and the type;
   the import writes exactly that document. Or
2. no stored entity has the `rtId` of the seed entity, and the stored one has the same well-known name under exactly the same
   type, unless another seed entity names its `rtId`.

"Stored" means: in the tenant with the source of this blueprint; for tenant-owned seed entities, with any source. "Locked" is
`rtBlueprintLocked` of the stored entity. Whether a user changed a locked entity makes no difference: the lock says that the
blueprint owns it. `BlueprintServiceDerivedTypeTests.EveryRowOfTheTable` has test cases for every row and mode.

**Product-owned seed entities**

| # | Old seed | New seed | Stored entity | Type | Identity | Changed by the user | Locked | `Safe` | `Merge` | `Full` |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 | no | yes | none | - | - | - | - | added | added | added |
| 2 | yes | yes | none, the user deleted it | - | - | - | - | added | added | added |
| 3 | yes | yes | yes | same | same `rtId` and name | yes or no | yes | kept | written | written |
| 4 | yes | yes | yes | same | same `rtId` and name | yes or no | no | conflict | conflict | conflict |
| 5 | yes | yes | yes | same | same `rtId`, other name | yes or no | yes | kept | written | written |
| 6 | yes | yes | yes | same | same `rtId`, other name | yes or no | no | conflict | conflict | conflict |
| 7 | yes | yes | yes | other, same collection | same `rtId`, same or other name | yes or no | yes | kept | written | written |
| 8 | yes | yes | yes | other, same collection | same `rtId`, same or other name | yes or no | no | conflict | conflict | conflict |
| 9 | yes | yes | yes | same | other `rtId`, same name | yes or no | yes | kept | kept, the seed entity is added next to it | like `Merge` |
| 10 | yes | yes | yes | same | other `rtId`, same name | yes or no | no | conflict | conflict | conflict |
| 11 | yes | yes | yes | other | other `rtId`, same name | yes or no | any | two entities: the seed entity follows row 1, the stored one row 13 or 14 | same | same |
| 12 | yes | yes | yes | in another collection | same `rtId` | yes or no | any | like row 11 | same | same |
| 13 | yes | no | yes | - | - | yes or no | yes | kept | kept | deleted |
| 14 | yes | no | yes | - | - | yes or no | no | kept | kept | conflict |
| 15 | yes | no, and no entity of its type or a base type either | yes | - | - | yes or no | any | kept | kept | kept |
| 16 | no | no | yes, of the tenant or another blueprint | - | - | - | any | kept | kept | kept |
| 17 | any | yes | yes, of the tenant or another blueprint | any | same `rtId` | yes or no | any | written | written | written |

**Tenant-owned seed entities** (`rtBlueprintLocked: false` in the new seed)

| # | Old seed | New seed | Stored entity | Type | Identity | Changed by the user | Locked | `Safe` | `Merge` | `Full` |
|---|---|---|---|---|---|---|---|---|---|---|
| 18 | no | yes | none | - | - | - | - | added | added | added |
| 19 | yes, also under another name or type | yes | none, the user deleted it | - | - | - | - | stays deleted | stays deleted | stays deleted |
| 20 | yes | yes | yes | same | same `rtId` and name | no | any | kept | written | written |
| 21 | yes | yes | yes | same | same `rtId` and name | yes | any | kept | kept | kept |
| 22 | yes | yes | yes | same, or other in the same collection | same `rtId` with another name or type, or another `rtId` with the same name and type | yes or no | any | kept | kept | kept |

A stored entity with another `rtId` and another type is another entity: the seed entity then follows row 18 or 19.

**When something goes wrong, and uninstall**

| # | Situation | Result |
|---|---|---|
| 23 | The import fails for an entity that gets another type (row 7, also on an install) | The update fails. The associations of the entity have the type it is stored with: the old one, or the new one when the import had already committed |
| 24 | A conflict is found only after the CK models were updated, because the preview could not read the type yet | The entity is kept in every mode, counted as skipped, and the result names it in a warning |
| 25 | Uninstall of a tenant-owned, unlocked entity stored under a type derived from the one in the seed | Kept, reported in `TenantOwnedKept` with the reason `NotComparable` |

- **conflict**: nothing is written or deleted, see [Conflict Resolution](#conflict-resolution). Rows 4, 6, 8 and 10 raise
  `UserModified`, row 14 `DeleteModified`.
- **deleted**: under the type the entity is stored with, once, together with its associations.
- **written**: the seed replaces the entity, with the exceptions of the next chapter. A new name or type is named in the
  `Note` of the preview entry. After a change of the type (row 7) the exceptions apply only when the new type is a base type
  of the old one; otherwise no value is carried over. Its associations, also those of other entities to it, get the new type
  before the seed is written.
- Row 17: the install and the update take such an entity over. A well-known name alone never does that.
- Mode `Migration` runs the script of the blueprint instead. A step that names a target by its well-known name follows the same
  rule: an entity stored under exactly the named type goes before entities of derived types.

> **Engine versions from r3.3.97 up to the release of this rule lose data.** When a seed has entities of a type and of a type
> derived from it (for example `Basic/TreeNode` and `Basic/Country`), `Full` deletes the entities of the derived type although
> the new seed contains them. Do not use `Full` for such a blueprint with an older engine; use `Merge`. Check beforehand: run
> `PreviewBlueprintUpdate` with mode `Full` and compare `EntitiesToDelete` with the entities the new seed really drops. Older
> engines also delete an entity the new seed renames in mode `Full`, and overwrite an unlocked one without a conflict in the
> other modes.

## Seed values never blank tenant values

Every `Upsert` import (blueprint apply and update, `ImportRt -r`, CK-migration entity writes) is a
full replace of the entity. The engine therefore guards the attributes the blueprint owns
(`SeedOwned`, the default for an attribute without an ownership mark). Attributes owned by the tenant
(`TenantOwned`, `RuntimeState`, `Secret`) are kept as before.

For a `SeedOwned` attribute the decision is made per attribute by `SeedValueGuard.Decide`:

| Existing entity | Seed | Result |
|-----------------|------|--------|
| no value stored | anything | seed value lands |
| empty value | anything | seed value lands |
| non-empty | different non-empty value | **seed wins** (blueprint-owned change, as before) |
| non-empty | empty value (`null`, `""`, empty array, record with only empty members) | **existing kept**, reported (`SeedEmpty`) |
| non-empty | attribute omitted, attribute has no CK default | **existing kept**, reported (`SeedOmitted`) |
| non-empty, equals the CK default | attribute omitted, attribute has a CK default | seed (the default lands again), **no finding** |
| non-empty, differs from the CK default | attribute omitted, attribute has a CK default | **existing kept**, reported as `ResetToDefault` |
| non-empty JSON text | non-empty JSON text with an empty string where the existing has a non-empty one | **existing kept as a whole**, reported as `SeedEmptiesJsonField` with the path of the first emptied field (an "empty skeleton" such as the EDA adapter configuration; own reason) |

"Empty" is narrow on purpose: numbers, booleans, enums, dates and time spans are never empty, so an
explicit `0`, `false` or the first enum member in a seed is a value the author chose and replaces
the tenant's value. They are only kept when the seed omits the attribute altogether. Records are
kept or replaced as one unit. For JSON text, properties the seed does not mention and numbers or
booleans are never judged; only a string leaf that the seed empties counts.

An attribute with a CK default is never blank once the seed omits it: the import writes the default
again (the whole collection for `StringArray` / `IntArray`, the first entry otherwise). An enum such
as `NavigationFilterMode` (default `0`) at its default therefore causes no finding at all; off its
default the update would reset it, which is reported as `ResetToDefault` rather than as blanking.
A seed that declares the attribute as `null` or empty is still `SeedEmpty`, because a declared null
is written as null and the default does not apply.

`SeedEmpty` means exactly that the seed value is empty. A non-empty seed value is never `SeedEmpty`: when it is a JSON text that empties one string field the tenant filled, the reason is
`SeedEmptiesJsonField`. The tenant value still wins by default, because that field may be a credential, but the report says which field is emptied, e.g. `string (184 chars), empties
$.valueAttribute`. When the new seed clears that field on purpose (a dashboard widget switched from a
query value to a formula, for instance), confirm the attribute (`--confirm-blanking <rtId>:<attribute>`)
and the whole seed value lands.

Every kept (or, under policy `Allow`, applied) case is logged as a warning and listed in
`IImportRtModelCommand.GuardEntries` (rtId, CK type, attribute, reason `SeedEmpty` /
`SeedEmptiesJsonField` / `SeedOmitted` / `ResetToDefault`,
applied or kept). The default policy is `RtImportBlankingPolicy.Keep`; `Allow` exists only for an
explicit operator confirmation.

**Consequence for blueprint authors.** A seed can no longer clear a value that a tenant has filled.
If an update must really remove such a value, either mark the attribute's ownership correctly
(an attribute a tenant types in belongs to `TenantOwned`), use a CK migration `Update` action, or
let the operator confirm the blanking explicitly. Blueprint-owned changes to a non-empty value keep
working unchanged. Merge, Safe and Full update modes only decide which entities are imported; the
guard applies to all of them.

### Preview and explicit confirmation

The same detection (`SeedBlankingDetector`, built on `SeedValueGuard`) feeds the update preview, so
what the preview announces is exactly what the apply keeps.

- `BlueprintUpdatePreview.BlankedAttributes` lists, for every locked entity the update would touch,
  each attribute whose non-empty tenant value the seed would blank: `rtId`, `ckTypeId`,
  `attributeName`, `reason` (`SeedEmpty` / `SeedEmptiesJsonField` / `SeedOmitted` / `ResetToDefault`),
  `currentSummary`, `incomingSummary` (kind and size only, e.g. `string (223 chars)`, `empty string`,
  `omitted`; never the value, which may be a credential. For `ResetToDefault` the incoming summary names
  the CK default, e.g. `default (0)` with current `int32`: model content, not tenant data. For
  `SeedEmptiesJsonField` it adds the JSON path of the first emptied field, e.g. `string (184 chars),
  empties $.valueAttribute`: a field name from the seed, never a value). `reason` is an open set;
  clients must tolerate values they do not know and `appliedOnUpdate` (always `false` in a preview).
- `BlueprintUpdateOptions.AllowBlanking` (engine policy `Allow`) confirms every listed blanking;
  `BlueprintUpdateOptions.ConfirmedBlankings` (`[{ rtId, attributeName }]`) confirms exactly those
  entity/attribute pairs. Default: nothing is confirmed, the update proceeds and keeps the tenant
  values.
- `BlueprintUpdateResult.BlankedAttributes` repeats the list with `appliedOnUpdate` telling what
  happened (`false` = kept, `true` = blanked on confirmation), so nothing is silent. A warning
  counts the kept ones.
- Engine level: `IImportRtModelCommand.ImportModelAsync(..., blankingPolicy, confirmedBlankings)`.

## Updates

```csharp
public async Task UpdateTenantAsync(string tenantId)
{
    var info = await _blueprintService.GetUpdateInfoAsync(tenantId);
    if (info?.RecommendedVersion == null) return;

    var preview = await _blueprintService.PreviewUpdateAsync(
        tenantId, info.RecommendedVersion, BlueprintUpdateMode.Merge);

    Console.WriteLine($"+{preview.EntitiesToAdd} ~{preview.EntitiesToUpdate} -{preview.EntitiesToDelete}");
    foreach (var c in preview.Conflicts) Console.WriteLine($"!  {c.Description}");

    var result = await _blueprintService.ApplyUpdateAsync(
        tenantId,
        info.RecommendedVersion,
        BlueprintUpdateMode.Merge,
        new BlueprintUpdateOptions());

    if (result.Success)
        Console.WriteLine("Update applied");
}
```

### Preview and install of a blueprint that is not installed - adoption

A tenant can hold the content of a blueprint without an installation of it: the entities came from a manual `ImportRt`, an
older install without an installation record, or another blueprint with the same rtIds. `PreviewUpdateAsync` for such a
blueprint (no history entry of its name) diffs the seed against the tenant with the normal output contract instead of a
placeholder:

- a seed entity is matched **by rtId** against every tenant entity of its type, whatever its `RtBlueprintSource` (the install
  upserts by rtId). Matched and differing = `EntitiesToUpdate` with the attribute changes in `Changes`; matched and equal =
  `EntitiesUnchanged`; not matched = `EntitiesToAdd`. A well-known name that a tenant entity with another rtId already uses is
  no match (the install would create a second entity) and is named in a warning;
- tenant-owned seed entities the tenant holds are in `TenantOwnedSkipped`, blanked attributes in `BlankedAttributes`, as for an
  installed blueprint; a tenant entity with `RtBlueprintLocked = false` is a `UserModified` conflict (`UpdateBlueprint` skips it, `InstallBlueprint` would overwrite it - resolve it first);
- nothing is deleted, in any mode (also `UpdateBlueprint -m Full` without an installation: entities that carry the blueprint's source from an earlier install are no orphans of a version in effect);
- warnings say that the blueprint is not installed, how many entities are adopted, and which of them carry the source of another
  blueprint (they are taken over); `Safe` reports only the adds, `Migration` keeps the "no migration script" conflict.

**Adopt path:** run the preview, check the changes, then `InstallBlueprint` (`ApplyBlueprintAsync`): it upserts exactly the listed
adds and updates (runtime-state and tenant-owned attributes are kept, seed values never blank tenant values), stamps them with
the blueprint's source and lock, leaves every other tenant entity alone and records the installation. From then on
`PreviewUpdateAsync` / `UpdateBlueprint` work against the installation (a preview of the same version shows everything
unchanged). `UpdateBlueprint` (`ApplyUpdateAsync`) without an installation uses the same diff. Tests:
`BlueprintServiceAdoptionPreviewTests` (engine), `BlueprintServiceIntegrationTests.PreviewWithoutInstallation_*` (engine-mongodb).

### CK upgrade guard

`PreviewUpdateAsync` also reports which installed CK models the blueprint's `ckModelDependencies` would break (`CkUpdateSet`, `CkUpgradeBlockers`,
`IsCkUpgradeBlocked`) when the host registers an `IBlueprintCkUpgradeGuard`. `ApplyUpdateAsync` / `ApplyBlueprintAsync` refuse a blocked set before
the first change when `CkUpgradeGuard = BlueprintCkUpgradeGuardMode.Enforce` (result flag `IsCkUpgradeBlocked`, tenant unchanged); `ForceBreakingUpdate`
proceeds and returns the forced blockers; `Off` (the default) never asks the guard on apply. See `docs/blueprint-engine.md` and the user documentation
(`constructionKits/blueprints.md#ck-upgrade-guard`).

### Seed guards

A host service can judge the **seed entities** of a blueprint before anything is written, by registering one or more
`IBlueprintSeedGuard` (`Runtime.Contracts/Blueprints`, same pattern as the CK upgrade guard). `ApplyBlueprintAsync` asks
every guard for the seed of every blueprint it imports - the root and each transitive dependency that is not installed in
that version (operation `Install`, or `ReApply` for a forced re-apply or another installed version) - before the first CK
model is installed; `ApplyUpdateAsync` asks for the target seed (operation `Update`), also on a dry run. The guard gets
the seed as the apply would import it (variables resolved, `rtBlueprintSource` stamped). A refusal fails the operation
with message **57** (one per refusal: blueprint, CK type, entity key, reason code, text), a guard that throws or a seed that
cannot be read with message **56**; in both cases nothing is written. A host without a guard is unchanged.
A guard reports a finding that does not refuse the seed with `BlueprintSeedGuardContext.AddWarning`: the engine adds it
as a warning with message **58** to the install result (`OperationResult`, the `Warnings` of the API answer) and to the
`Warnings` of an update result; it never stops the operation.

The asset repository registers `BlueprintPipelineRoleGrantSeedGuard`: a `System.Communication/PipelineRoleGrant` with
scope `AllAdapters` needs a caller of the target tenant with `UserManagement`; a grant may name only roles the same
seed declares and never a platform role; an adapter reference that matches no adapter of the tenant is a warning.

`BlueprintPlatformRoleNames` (`Runtime.Contracts/Blueprints`) is the one list of platform role names (the identity
bootstrap seed plus `TenantAdmin`) that the asset repository's seed guard and the communication controller refuse in a
blueprint grant; `Contains` ignores case and surrounding white space. `BlueprintSeedElementIds.ReadStrings` reads a
string-array seed value (list, JSON array or single text; trimmed, blank entries dropped) for both sides.

`IBlueprintService.ReadSeedEntitiesAsync(tenantId, blueprintId)` returns the seed of a blueprint version in the same shape,
read-only (`null` when the blueprint or its seed file cannot be read or parsed - never `[]`, which means "the seed
declares nothing"). The communication controller uses it to check that a role grant entity in the tenant is exactly what
the installed blueprint declares.

`BlueprintSeedElementIds` (`Runtime.Contracts/Blueprints`) is the one definition both sides use to read a seed entity:
`IsType` / `IsElement` compare a CK id without versions (`Model/Element`, `Model-1.2.3/Element-1`, and for attributes
the bare element name), `FindAttributes` returns every attribute of an entity that names a given element, and
`FindDuplicateAttributes` names the elements an entity sets more than once. A guard and a later comparison that use it
accept exactly the same ids, so a value the guard overlooks cannot be one the comparison acts on; an entity with a
duplicate attribute is refused by both (which value the import keeps is not defined).

An update can save the values it overwrites before its first change. This is off by default, and preview and result then say that
there is no way back, see [Backup and Rollback](#backup-and-rollback).

### Archive columns a seed adds

`Archive.Columns` is seed-owned, but an activated archive has a table. When a seed (install, `--force` re-apply, update, or
`ImportRt`) adds a column to an archive that is `Activated`, the import does not write it with the definition: it adds it after the
commit through the archive lifecycle - an ingested column with `ALTER TABLE … ADD COLUMN` (nullable, history kept), a computed column
through the computed-column add (Pending, storage, background backfill job, Active). The update result lists every addition in
`ArchiveColumnsAdded` (archive, column, computed or not, backfill job, error); an install reports them as info messages. A failed
addition fails the apply after the entities are committed, the column stays out of the definition, and applying again retries it.
Removing or retyping a column of an activated archive is still refused, and a column added to a disabled archive that was
activated before is refused until it is enabled again. Seed computed columns declare `Path: ""` and `Required: false`.
Rules: the stream-data archive concept of octo-construction-kit-engine-mongodb, §10.

### Runtime state and formula changes of existing archive columns

A column carries runtime state the seed never holds: the version pointer of a computed column (`ComputedVersion`; its values live
in the physical column `{name}__v{N}` after a formula change), its `ComputedState` and a formula change in progress
(`PendingFormula`). The import replaces the whole `Columns` list, so for every column the archive already has (an ingested column by
its path, a computed column by its name) it carries these runtime members over from the stored column; the stored value wins, also
when a seed names one. A re-apply with the live formula therefore leaves a computed column at its version and state.

When the seed formula of a computed column of an **activated** archive differs from the live one, the definition keeps the live
formula and the import queues the same versioned change as `UpdateComputedColumnFormula` after the commit
(`IArchiveLifecycleService.EnqueueUpdateComputedColumnFormulaAsync`: storage `{name}__v{N+1}`, background backfill, atomic swap).
Readers see the previous values until the backfill is done. The lifecycle compares the normalised (physical) formula, so a seed that
writes the live formula in the logical spelling changes nothing. The update result lists queued changes in `ArchiveFormulaChanges`
and as warnings; an install reports them as info messages. A change that cannot be queued (for example while a backfill of the
column still runs) fails the apply after the entities are committed; the column keeps its live formula and applying again retries
it. A seed formula equal to the change in progress (compared normalised) is no new change; a seed that drops the formula of a computed column of a guarded archive is refused. A formula change on a disabled archive that was activated
before is refused until it is enabled again. On an archive without a table (never activated, or `Failed`) the seed formula is
written as before and the runtime members are kept; those of a deleted (archived) archive come from the seed.

### Order of archive columns

The order of `Columns` carries no meaning: a column is identified by its key (the physical name of an ingested path, the name of a
computed column) in the table and in every check above. The archive lifecycle appends a column a seed adds, so after an install or
update the tenant can hold the columns in another order than the seed (a production tenant, a customer model: the computed columns
behind the ingested ones). Two rules keep that from turning into a change:

- **Preview** (`BlueprintEntityComparer`): two lists of archive columns (`System.StreamData/CkArchiveColumn`) are paired by column key,
  not by position. The same columns in another order, with runtime members only on the tenant side, are no change; a changed formula,
  an added or a missing column still is. Lists without a key on every element, or with a duplicate key, compare by position as before.
  Any other record array keeps comparing by position.
- **Apply** (`ArchiveDefinitionGuard.KeepColumnOrder`, after `KeepColumnRuntimeState`): the import writes the columns the archive already
  has in the stored order, then every other column in seed order. A re-apply writes the list the tenant holds; a seed cannot reorder
  the columns of an existing archive (there is nothing to reorder for).

## Archives and rollups in a blueprint

A blueprint ships stream-data archives (raw, time-range, rollup) as seed entities. On **install, forced re-apply and update** the
engine activates every archive **the seed import created** and queues the backfill of every new rollup, so a fresh tenant gets
working archives without `ActivateArchive` / `BackfillRollup`:

1. Before the import, `BlueprintArchiveActivator.CollectAsync` records which archive entities of the seed (types derived from
   `System.StreamData/Archive`) the tenant does not hold yet (looked up by rtId). Only these are "new".
2. After the import committed, `BlueprintArchiveActivator.ActivateAsync` activates them through `IArchiveLifecycleService`: raw and
   time-range archives first, then rollups so that every rollup comes after the new rollups it reads from (a rollup needs activated
   sources). Then, for every rollup that was activated, `IRecomputeOrchestrator.EnqueueBackfillFromSourceAsync` queues a durable
   background backfill over the history of its sources (never inline). Empty sources = "nothing to backfill"; a rollup of a new rollup
   gets its history when the backfill of its source commits and propagates (one level per recompute).
3. The result lists every archive of the seed (`BlueprintApplicationResult.ArchiveActivations`, `BlueprintUpdateResult.ArchiveActivations`,
   type `BlueprintArchiveActivation`): `Activated`, `SkippedPreExisting`, `SkippedOptOut`, `SkippedStreamDataDisabled` or `Failed` with a
   reason, and per rollup `Backfill` (`Queued` + job rtId, `NothingToBackfill`, `NotQueued`, `Failed`). Install adds a summary info message
   (70) and one warning (71) per skipped group, failed archive or backfill that was not queued; update puts the warnings into `Warnings`.

Rules:

- **Archives that existed before are never touched**, whatever their status: a re-apply (also `--force`) is idempotent, and an archive an
  operator left `Created` or `Disabled` on purpose stays so. A blueprint update that adds an archive activates exactly that one. (Changing
  the definition of an existing rollup is tracked separately.)
- **Opt-out** per archive: `archiveActivation.exclude` in `blueprint.yaml` lists rtIds or well-known names (case-insensitive) that stay
  `Created`. An entry that matches no archive of the seed is a warning. A rollup whose new source is excluded fails (its source is not active).
- **Stream data off** (the tenant's stream data is switched off): the apply **succeeds** and leaves the stream-data part out, because the CK
  model `System.StreamData` is service-managed (only `EnableStreamData` installs it) and the catalogs do not offer the floor a blueprint
  declares (for example `System.StreamData-[1.2,2.0)`), so it can neither be satisfied nor installed. The engine therefore (install, forced
  re-apply and update alike) does not install or validate `System.StreamData` (blueprint `ckModelDependencies` and the seed's `dependencies`),
  does not import the seed entities of that model (the archives, `System.StreamData/RawArchive`, `RollupArchive`, ...) and applies the rest of
  the blueprint as usual (`BlueprintStreamDataGate`). Entities of other models that merely refer to an archive keep the reference; queries on
  it fail until the archive exists. The result lists every left-out archive as `SkippedStreamDataDisabled` ("not imported", they do not exist
  yet) and carries warning 72 (the model is skipped) and warning 71 (the archives were not imported); an update puts both texts into
  `Warnings`. An update takes the archives out before it compares the seed with the tenant (`ComputeUpdateDiffAsync`), because a tenant that
  never had stream data does not know their types. Preview, dry run, backup and apply therefore agree: the archives count neither as added nor
  as updated and are not in the backup, and the preview and the dry run name them in a warning ("will not be imported"). An archive the tenant
  still holds from the time its stream data was on is left alone while the seed contains it. After `EnableStreamData`, re-apply the
  blueprint with force: the archives are then new to the tenant and are created and activated as above. With no stream-data backend in the host
  (no `IStreamDataTenantServicesProvider` registered) nothing is known about the tenant: the blueprint is applied as before, new archives stay
  `Created` and one warning says so.
- **A failed activation never fails the apply** (the seed is committed): the archive ends `Failed` (retry with `RetryArchiveActivation` once
  the cause is fixed) and is reported with the reason; the other archives go on. A rollup on a failed source is not attempted and is `Failed` too.
- **LOCF backfill guard**: a new rollup with `TimeWeightedAvg` or `StateDuration` over a raw (non-windowed) source is activated, but its backfill is
  **not** queued (the LOCF statement trips the CrateDB memory breaker over a long history); the result and a warning name the tracking item. The rollup
  aggregates new buckets. The guard is removed once the LOCF backfill is fixed.
- An archive without an rtId in the seed cannot be identified before the import and is not activated (warning). Give seed archives an rtId.
- Seed archives carry `Status: 0` (Created) or omit it; `Archive.Status` is runtime state.
- The host wiring is `IStreamDataTenantServicesProvider` (`Runtime.Contracts/StreamData`), an optional constructor dependency of
  `BlueprintService` implemented in engine-mongodb (`TenantStreamDataServicesProvider`). Rights: activation runs as part of the blueprint
  operation, which needs the same API policy as `ActivateArchive`.
- Tests: `BlueprintArchiveActivatorTests`, `BlueprintServiceArchiveActivationTests` (incl. stream data off on install, update and forced re-apply) (Runtime.Engine.Tests); engine-mongodb
  `BlueprintArchiveActivationIntegrationTests` (MongoDB + CrateDB: activation, re-apply, update, stream data off, backfill to completion and the
  rollup of a rollup converging).

### What a successful update records

A successful update writes **two** records, in this order:

1. The installation row (`ITenantBlueprintInstallations`) — `BlueprintId` moves to the target
   version and `LastUpdatedAt` is stamped with the apply timestamp. `InstalledAt`,
   `IsDependency`, `ResolvedDependencies` and `SeedDataChecksum` are carried over from the
   existing row. If the row is missing (a tenant that only ever got history entries), it is
   created as a root installation.
2. The history entry (`ITenantBlueprintHistory`) — append-only, sharing the same timestamp.

The installation row goes first on purpose: it is the live view of what is in effect, the
history is the audit log, and there is no transaction spanning both stores. If the installation
upsert fails, the update is reported as failed and **no** history entry is written, so both
records stay on the previous version and a repeated update repairs them idempotently.

Two consequences worth knowing:

- Updates do not re-resolve blueprint dependencies (only CK model dependencies), so
  `ResolvedDependencies` is preserved as-is. A target version that declares new blueprint
  dependencies needs an explicit install to pull them in.
- Conflicts skipped via `ContinueOnError` do not hold the row back: skipped entities are
  unlocked and therefore user data, while the row states which blueprint version is in effect.

## Conflict Resolution

A conflict is raised when an unlocked tenant entity (`rtBlueprintLocked = false`) is in the way of an update, unless the seed itself declares the entity tenant-owned (see above): that entity is skipped without a conflict. Two conflict types exist:

| Type             | Triggered when                                                                                                |
|------------------|---------------------------------------------------------------------------------------------------------------|
| `UserModified`   | The seed wants to update this entity, but the tenant entity has been unlocked.                                |
| `DeleteModified` | Full mode wants to delete this entity (no longer in seed), but the tenant entity has been unlocked.           |

Default per-entity resolution is `Skip`. The caller can override per-entity:

| Resolution      | Behaviour                                                                                                              |
|-----------------|------------------------------------------------------------------------------------------------------------------------|
| `KeepUser`      | Keep the user's version, skip the blueprint change.                                                                    |
| `KeepBlueprint` | Apply the blueprint's version. **UserModified**: seed is re-applied and the entity is re-locked. **DeleteModified** (Full only): entity is erased. |
| `Merge`         | Currently treated as KeepUser (semantic 3-way merge is out of scope).                                                  |
| `Skip`          | Skip this entity.                                                                                                      |

```csharp
var options = new BlueprintUpdateOptions
{
    ConflictResolutions = new Dictionary<string, ConflictResolution>
    {
        ["507f1f77bcf86cd799439011"] = ConflictResolution.KeepBlueprint,
        ["507f1f77bcf86cd799439012"] = ConflictResolution.KeepUser,
    }
};
```

`KeepBlueprint` overrides take effect in the same call — the apply path treats explicitly-resolved conflicts as non-blocking and routes them through the same import / delete pipeline.

## Migration Scripts

For non-additive changes (rename, delete, transform), ship a migration script and reference it from `blueprint.yaml`:

```yaml
# MyBlueprint-2.0.0/migrations/from-1.0.0.yaml
$schema: https://schemas.meshmakers.cloud/blueprint-migration.schema.json
sourceVersion: "1.0.0"
targetVersion: "2.0.0"
description: "Migration from v1 to v2"

preConditions:
  - type: EntityExists
    target:
      ckTypeId: System/Entity
      rtWellKnownName: MainConfig

steps:
  - stepId: rename-config-field
    action: Transform
    target:
      ckTypeId: System/Entity
      blueprintSourceOnly: true
    transform:
      type: Rename
      sourceAttribute: LegacyVersion
      targetAttribute: Version

  - stepId: delete-deprecated
    action: Delete
    target:
      ckTypeId: System/Entity
      rtWellKnownName: LegacyConfig
      blueprintSourceOnly: true

postValidations:
  - validationId: still-have-config
    type: EntityCount
    target:
      ckTypeId: System/Entity
    expectedCount: 5
    severity: Error
```

Reference from the manifest:

```yaml
migrations:
  - fromVersion: "1.0.0"
    scriptPath: "migrations/from-1.0.0.yaml"
```

`fromVersion` is matched against the version of **this blueprint** currently installed on the
tenant — resolved via `ITenantBlueprintHistory.GetCurrentByBlueprintNameAsync`, so other
blueprints applied to the tenant later do not interfere.

If no `fromVersion` matches, an update requested in `Migration` mode **fails**: the preview
raises a blocking `MissingMigrationScript` conflict (entity id `migration:<blueprintId>`) and
`ApplyUpdateAsync` returns `Success = false` with the installed version and the available
`fromVersion` values in the error. Earlier versions degraded to `Merge` with only a warning and
still reported success, so the deletes and renames the script was meant to perform silently did
not happen. The old behaviour is still reachable for programmatic callers via
`BlueprintUpdateOptions.ContinueOnError`, which downgrades the failure to a warning and applies
the seed data in `Merge` mode; the REST/GraphQL/CLI paths do not expose that flag, so there
`-m Migration` either runs the script or fails.

### Supported step actions

| Action      | Purpose                                                                                          |
|-------------|--------------------------------------------------------------------------------------------------|
| `Add`       | Insert an entity (data carries the full `RtEntityTcDto` payload).                                |
| `Update`    | Update attributes on matching entities (data is a `{ attributeName: value }` dict).              |
| `Delete`    | Erase matching entities (`DeleteOptions.Erase` — permanent).                                     |
| `Rename`    | Rename an attribute on matching entities (shorthand for `Transform` of type `Rename`).           |
| `Transform` | Type-driven: `Rename`, `Copy`, `Delete`, `SetValue`, `MapValue`.                                 |

Primitive attribute updates are coerced via the CK model's declared `AttributeValueTypesDto`. Record / RecordArray attributes are rejected from scalar migration payloads with a clear error.

### Conditions & Validations

| Construct                                                | Type                                                       | Notes                                                                  |
|----------------------------------------------------------|------------------------------------------------------------|------------------------------------------------------------------------|
| `preConditions[]`                                        | `EntityExists` / `EntityNotExists` / `AttributeEquals`     | Block the entire migration before any step runs.                       |
| `step.condition`                                         | same as above                                              | Skip this specific step if the condition is not met.                   |
| `postValidations[]`                                      | `EntityCount` / `EntityExists` / `ReferenceIntegrity`*     | Run after steps; surface as warnings or errors per `severity`.         |

\* `ReferenceIntegrity` is currently a no-op placeholder.

## Uninstall

```csharp
var result = await _blueprintService.UninstallAsync(
    tenantId,
    blueprintName: "InfrastructureStarter",
    cascade: false,
    cancellationToken);

if (!result.Success && result.BlockingDependents.Any())
{
    Console.WriteLine($"Blocked by: {string.Join(", ", result.BlockingDependents)}");
    // re-run with cascade: true to uninstall dependents too
}
```

| Behaviour              | Default                                                                                       |
|------------------------|-----------------------------------------------------------------------------------------------|
| **Refcount check**     | If any other installed blueprint depends on this one, uninstall is blocked.                   |
| **Owned entity erase** | The seed entities of the blueprint whose tenant copy carries `rtBlueprintSource == <this blueprint full id>` and `rtBlueprintLocked = true` are erased permanently. The match is version-exact and uses the version named by the installation row, i.e. the version currently in effect. |
| **Tenant-owned seed entities** | Seed entities with `rtBlueprintLocked: false`: erased when the tenant never edited them, kept with a reason otherwise — see below. |
| **Other unlocked entities** | A product-owned seed entity whose tenant copy the user unlocked (`rtBlueprintLocked = false`) is kept as user data, with a warning. |
| **Cascade**            | `cascade: true` uninstalls dependents first and orphan-cleans dependencies of the target.     |
| **Associations**       | Erasing an entity removes its associations, so no association is left pointing to an erased entity. |

### Tenant-owned seed entities on uninstall

An uninstall gives the tenant back without the content the blueprint seeded and the tenant never touched. For every
tenant-owned seed entity (the seed sets `rtBlueprintLocked: false`) that the tenant holds with this blueprint's
`rtBlueprintSource` and unlocked:

- **Unedited → erased.** The tenant entity equals the seed of the installed version, read from the catalog — the comparison
  of the update rule (see [product-owned and tenant-owned seed entities](#product-owned-and-tenant-owned-seed-entities)),
  with no stored hash, **plus the `TenantOwned` attributes**, because they hold the content a tenant edits (a page's summary,
  sections, status) — and it has the seed's `rtId` and the seed's well-known name (a name the tenant added to an entity the
  seed leaves unnamed is an edit). Counted in `EntitiesDeleted`, listed in `DeletedEntities` (`TenantOwned = true`).
- **Edited → kept**, listed in `TenantOwnedKept` with the reason `Edited`:
  - another attribute value (including `TenantOwned` ones), renamed, or held under another `rtId`;
  - or an entity outside the blueprint attached itself to it through a **to-one** association (a version the tenant wrote
    for a seeded page: `VersionOf` is to-one out of the version). `ReferencedBy` then names the attached entity.

  Not compared: `RuntimeState` and `Secret` attributes, and edits reverted to the seed count as unedited.
- **Referenced → kept**, reason `Referenced`, with the runtime ids of the referencing entities in `ReferencedBy`:
  - **directly referenced from outside the blueprint**: an entity the tenant created, another blueprint's entity or a
    system entity shares an association with it (a tenant page links to a seeded page). The entity's own seed-declared
    link out of the blueprint (to a system entity, say) does not count; it is erased with it;
  - **seeded child of an entity that stays**: the seed declares a to-one association from it to a kept entity of this
    blueprint (the seeded version of a kept page). This repeats for children of children;
  - **to-one parent of an entity that stays**: a kept entity's to-one association within the seed keeps its target (a
    version referenced from outside keeps its page), so no kept entity is left pointing to an erased one. This repeats
    upward along to-one roles only;
  - an association the tenant created between two entities of this blueprint's seed, when the other one stays. An
    association counts as seed-declared only with the same origin, target and role (role compared without the model
    version); a second association under another role is the tenant's.

  A seed entity the tenant holds under **another blueprint's** `rtBlueprintSource` (adopted) counts as outside this
  blueprint: it stays, so an association with it keeps the entity like a tenant entity would.

  **Associations the seed declares between its own entities do not spread a keep**: a page that stays does not keep the
  pages it links to (seed `LinksTo`, to-many), nor the pages that link to it. Those links go with the erased entities. On
  kb-test2 one tenant link and one tenant version used to keep all 23 pages of System.Ai.Builder. Now they keep 2 pages
  and their seeded versions; the other 21 pages and their versions are erased.

  An association end is matched to an entity by `rtId` and a CK type that can be the same: equal, missing on one side, or
  the same type name under another model spelling (its stored CK type need not be spelled like the seed's). An `rtId` the
  entities of the uninstall carry under several CK types (seeds reuse an `rtId` across types) needs the exact type. When that
  cannot decide, the end counts as staying.

  Associations with entities this uninstall erases (locked entities, other unedited entities, entities of dependents a cascade
  removes first) do not count. When an erase fails (reported as a warning, the entity stays and a tenant-owned one is listed
  with the reason `EraseFailed`), the rules are applied again before the next erase; entities erased before the failure stay
  erased.
- **Not comparable → kept**, reason `NotComparable`: the CK type is not in the cache, the entity is stored under another type than
  the seed names, or the comparison failed.
- Locked entities are erased as before; entities with another blueprint's `rtBlueprintSource` are not touched.

Limits of the uninstall rules:
- "Seeded child" is generic: any to-one association the seed declares from an entity to a kept entity of the same
  blueprint. A seed that points its entities at a shared tenant-owned parent through a to-one role, such as a folder that
  stays, keeps all of them. System.Ai pages have no such role; `VersionOf` is their only to-one link.
- An update keeps `TenantOwned` values. After an update whose seed changed a `TenantOwned` attribute, the entity
  differs from the installed seed and counts as edited on uninstall. It is kept, never erased by mistake.
- Only associations are references. An entity that names another one in an **attribute** (for example a page that
holds the rtId of its current version, the pattern the update rule recommends for versioned content) does not keep it: an
edited page can be left with the rtId of an erased version. Installing the blueprint again re-creates that version under the
same rtId.

The kept entities are summarised in one warning as well. Installing the blueprint again creates no duplicates: it has no
installed version any more, so the kept entities are found by key and skipped as held tenant-owned entities (their content
stays), and the erased ones are created once.

### Dry run

`PreviewUninstallAsync(tenantId, blueprintName, cascade)` runs the same checks and the same classification without changing
anything: no entity is erased, the installation row stays and no notification is sent. The result carries `DryRun = true`,
`EntitiesDeleted` and `DeletedEntities` (what the uninstall would erase, cascaded blueprints included) and `TenantOwnedKept`
(what it would keep, with the reason). With `cascade: true` the dry run treats the entities of the dependents as erased
first, as the real run does. An erase that fails in the real run is reported as a warning and not counted, and it keeps the
unedited entities linked to it, so the real run can then delete fewer entities than the dry run announced. The real run
classifies again when it runs; it does not lock the entities between the dry run and the uninstall.

```csharp
var preview = await _blueprintService.PreviewUninstallAsync(tenantId, "System.Ai.Builder", cascade: false, cancellationToken);
foreach (var kept in preview.TenantOwnedKept)
{
    Console.WriteLine($"{kept.CkTypeId}/{kept.Key}: kept ({kept.Reason})");
}
```

## Multi-Blueprint Installation

A tenant can host any number of blueprints concurrently. Two services track this state:

| Interface                          | Purpose                                                                                       |
|------------------------------------|-----------------------------------------------------------------------------------------------|
| `ITenantBlueprintInstallations`    | The current set of installed blueprints (one row per blueprint, with `IsDependency` flag). The row mutates to the new version on every update. |
| `ITenantBlueprintHistory`          | Append-only operation log (install, update, rollback, uninstall) with timestamps and counts.  |

```csharp
var installations = await _installations.GetInstalledAsync(tenantId, ct);
foreach (var i in installations)
{
    var role = i.IsDependency ? "(dep)" : "(root)";
    Console.WriteLine($"{i.BlueprintId} {role}  installed {i.InstalledAt:u}");
}
```

Because a tenant carries several blueprints, "the current blueprint" only ever means something
per blueprint name:

| Call                                                    | Answers                                                                 |
|---------------------------------------------------------|-------------------------------------------------------------------------|
| `ITenantBlueprintHistory.GetCurrentAsync(tenantId)`     | The blueprint applied to the tenant **last**, whichever one that is. Only meaningful on a single-blueprint tenant. |
| `GetCurrentByBlueprintNameAsync(tenantId, name)`        | The version of **that** blueprint in effect — what the update, preview and migration paths use. |
| `ITenantBlueprintInstallations.GetByBlueprintNameAsync` | The live installation row of that blueprint (state, not audit log).     |

`IBlueprintService.GetUpdateInfoAsync` has the same split: the two-argument overload describes
the last-applied blueprint, the overload taking a `blueprintName` describes the one asked for.
On the API surface both `blueprints.updateInfo` / `blueprints.current` (GraphQL) and
`GET blueprints/updates` / `GET blueprints/current` (REST) accept an optional `blueprintName`.

## Backup and Rollback

**Off by default.** `ApplyUpdateAsync` can save what it overwrites before its first change, as `System/BlueprintBackup` in the
tenant. It does so only when the host sets `BlueprintUpdateOptions.Snapshot`. Until then no backup is written, two updates do
not exclude each other, and preview, dry run and result name the cause `NoSnapshot` ("No backup, no way back" in the warnings of
preview and dry run). A host switches it on only when every service of the installation runs this engine, see **Protection**
below. There is no rollback command yet; the only way back today is a restore of the whole tenant.

A host that switches it on passes the same options to the preview (`PreviewUpdateAsync` with `BlueprintUpdateOptions`). The
overload without options previews an update with default options, so it says that no backup is taken.

**Saved** are the versions (blueprint and CK models), the mode and, per entity the update writes or deletes: each changed
attribute with the value before and the value written, the seed associations it adds or replaces, and the rtIds it adds. A
deleted entity is saved with all its attributes and associations, but not with its files: they are erased with it, and
`NotRestorable` names the attributes. Unchanged attributes are not saved. In Migration mode only the metadata is saved.
An entity the tenant archived is saved like any other: the import writes over it (it is exempt from the write rule for archived
entities) and makes it active again, so the backup reads archived entities too and keeps their old values. The import keeps
the tenant-owned values, the secrets and the creation stamp of an archived entity as of any stored entity (the blueprint lock is
checked only on entities that are not archived), so these need no old value in the backup. Its runtime state comes from the
seed, see [runtime-state-preservation.md](runtime-state-preservation.md) ("An archived entity"): the backup saves the
overwritten values, including the runtime members of the columns of a deleted archive. The update writes new blueprint stamps on
every entity, archived or not; the backup saves the old ones. `StateBefore` holds
the state of an entity that was not active (`Archived`); it is empty for an active or an added entity. Its archived
associations are not read: one the seed writes again is listed as added.
Each entity is saved with the CK type it is stored with. When the new seed gives an entity another type, the import replaces
it under the same `rtId`: the backup lists the old entity as deleted and the new one as added, so going back removes the added
one first.

**`BlueprintUpdateOptions.Snapshot`:**

- `Off`, the default: no backup is tried.
- `AllowWithout`: the backup is tried, and the update runs without one when it cannot be saved. Result and warnings then say "No
  backup, no way back" (cause `NoSnapshot`), the log has one warning with that text, blueprint and tenant. The preview says it
  before if the reason is known by then.
- `Required`: without a backup nothing is changed and `SnapshotErrorCode` is `BLUEPRINT_SNAPSHOT_FAILED` or
  `BLUEPRINT_SNAPSHOT_TOO_LARGE`; the error tells the operator to repeat it with the option `Snapshot = AllowWithout`. Only
  for hosts that offer the operator the option to update without a backup.

The backup is a transaction of its own: CK import, migration and seed import cannot share one with it. Before the seed is
written the backup is completed with the types and attributes of the new CK models. If that fails, `Required` writes no
entity, but CK models the update raised stay installed; `AllowWithout` drops the incomplete backup and goes on.

**One update at a time.** An update that saves a backup reserves its blueprint on the tenant. A second one of the same blueprint
is refused with `BLUEPRINT_UPDATE_RUNNING`, so two updates never mix their backups. The reservation of an update that crashed
ends after `LockMinutes`. It is renewed once, right before the seed is written; an update that lost it by then stops. Updates with
`Off` and installs without a backup do not take part.

**Installs** (`ApplyBlueprintAsync`) save a backup for every installed blueprint they change only when
`BlueprintApplyOptions.Snapshot` is set. The default is `Off`, so blueprints that services apply at start are unaffected.

**Verdict.** Preview, dry run and result carry `Reversibility` with one reason per cause: a CK migration with steps (judged
without counting the entities it finds), Migration mode, a column added to an archive that has a table, a previous blueprint
version that does not accept the new CK models or cannot be read, a backup that is too large, an update without a backup. An
update that cannot be undone still runs; it needs no confirmation. The preview judges the lowest CK version the blueprint
accepts. A service installs its own, possibly higher version of a model it manages; once the CK models are installed the
operation judges that version, so result and backup can name a migration the preview did not.

**Associations** are compared like the import does it, by role and ids. One that is stored with another CK type at an end than
the seed names (for the origin: a base or derived type) counts as already there. When the seed gives an entity another type,
its associations are saved with the old entity, and `ExistsAfter` says which of them the update keeps.

**Format.** Every backup has a `FormatVersion` (`BlueprintSnapshot.CurrentFormatVersion`, now 1), also in the list of the
store. A reader refuses versions it does not know; the store ignores newer ones. `StateBefore` belongs to format 1: it was
added before any host switched backups on, so no backup without it exists.

**Repeated update.** The backup of a failed update stays `Pending`. The next attempt takes its original values over where the
tenant still holds what the failed one wrote, and names the migrations the failed one ran.

**Retention and limits** (configuration section `BlueprintSnapshots`): `KeepPerBlueprint` (5), `MaxDocumentBytes`
(15,000,000; a larger backup is split into several documents), `MaxTotalBytes` (150,000,000), `LockMinutes` (30).
Uninstalling the blueprint deletes its backups.

**Protection.** A backup can hold personal data and secrets. `SnapshotJson` is on the list `WithheldAttributeValues`: GraphQL,
queries, filters and exports do not return it, and its content is never logged, also not in the MongoDB command log of level
Debug. **The withholding is part of the engine of the reading service:** a service with an older engine (bot or MCP service)
returns the content to a tenant administrator, so every service of an installation needs this engine before the first backup is
written. An encrypted Secret is kept in its encrypted
form; after its key was removed from the key ring it cannot be read any more. A Secret still stored as plain text is not
saved and is listed in `NotRestorable`. If the update itself turns an attribute into a Secret, the completed backup drops its
old plain text. A backup of an earlier update, or of one that stopped in between, still holds it until it is deleted. A **tenant dump contains the backups** like the entities themselves.

## Blueprint History

```csharp
var history = await _blueprintService.GetHistoryAsync(tenantId);
foreach (var e in history)
{
    Console.WriteLine($"{e.AppliedAt:u}  {e.BlueprintId}  {e.ApplicationMode}");
    Console.WriteLine($"  +{e.EntitiesCreated} ~{e.EntitiesUpdated} -{e.EntitiesDeleted}");
}
```

`ApplicationMode` values: `Initial`, `Update`, `Migration`, `ReApply`.

## DI Configuration

```csharp
services.AddBlueprintCatalogs(options =>
{
    options.AddLocalFileSystemCatalog("/path/to/blueprints");
});

services.AddRuntimeEngine();             // pulls in IBlueprintService et al.
services.AddMongoBlueprintSupport();     // wires MongoDB-backed history + installations
```

The blueprint service ships in `Runtime.Engine`. The backups of updates are stored through the runtime repository (`EntityBlueprintSnapshotStore`, registered by `AddRuntimeEngine()`). The MongoDB-backed history / installations persistence ships in `Runtime.Engine.MongoDb` and is registered with `AddMongoBlueprintSupport()`. For in-memory-only setups (unit tests), `AddRuntimeEngine()` registers in-memory defaults.

## Service-Managed Blueprints (`System.*`)

OctoMesh draws a convention line through the blueprint *name*:

| Name prefix    | Lifecycle                                                                                     |
|----------------|-----------------------------------------------------------------------------------------------|
| `System.…`     | **Service-managed.** Applied and updated automatically by the owning OctoMesh service.        |
| anything else  | **Admin-installable.** Picked up from a regular catalog; admin clicks Install in Studio.      |

Use `BlueprintIdExtensions.IsServiceManaged(blueprintId)` to check at runtime. The matching constant is `BlueprintIdExtensions.ServiceManagedNamePrefix` (`"System."`). Studio mirrors the same check in TypeScript (`blueprint-management.ts`) to hide Install / Re-apply controls for service-managed blueprints — manual install on a system blueprint would race the service for ownership.

The convention is on the name, not the catalog. A service-managed blueprint discovered through a `LocalFileSystemBlueprintCatalog` is still service-managed.

## Catalog Types

| Catalog                            | Description                                                                                       |
|------------------------------------|---------------------------------------------------------------------------------------------------|
| `LocalFileSystemBlueprintCatalog`  | Loads blueprints from the file system.                                                            |
| `EmbeddedResourceBlueprintCatalog` | Read-only catalog that aggregates every DI-registered `IBlueprintEmbeddedSource` (see below).     |
| `PublicGitHubBlueprintCatalog`     | Reads blueprints from a public GitHub Pages site (default: `meshmakers.github.io`).               |
| `PrivateGitHubBlueprintCatalog`    | Reads blueprints from a private/internal GitHub repository (writes via Octokit).                  |

```csharp
services.Configure<PublicGitHubBlueprintCatalogOptions>(o =>
{
    o.GitHubPagesUri = "https://meshmakers.github.io/";
});

services.Configure<PrivateGitHubBlueprintCatalogOptions>(o =>
{
    o.GitHubPagesUri = "https://meshmakers.github.io/blueprint-libraries-build/";
    o.GitHubApiToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
});
```

Both GitHub blueprint catalogs have an `IsEnabled` switch (default `true`). A disabled
catalog is neither read nor written: it does not appear in `ListBlueprints`, is ignored by dependency
resolution and installs, and `RefreshBlueprintCatalogs` reports it as skipped. Production installations
disable the private (main-lane) catalog so that only released blueprints are offered; in the services
this is `OCTO_PrivateOctoGitHubBlueprints__IsEnabled=false` (helm: `assetRepository.blueprintCatalog.privateGitHubEnabled`).
Blueprints already installed from a now-disabled catalog keep working; update checks only offer
versions from the remaining catalogs. Uninstalling such a version fails ("blueprint not found"),
because uninstall re-reads the installed version's seed data from the catalogs to find its entities.

> The private GitHub catalog reads via HTTP against the Pages URI and writes via Octokit. If GitHub Pages is disabled on the source repository, reads will 404 and the catalog is effectively write-only until Pages is enabled.

## Embedding Blueprints in a Service NuGet

Service-managed blueprints typically ship *inside* the owning service's NuGet (so a service version bump automatically rolls every tenant's blueprint forward). The pattern mirrors how CK models are embedded:

1. Lay out blueprint folders next to the CK model in the service's CK-model project:

   ```
   SystemCommunicationCkModel/
   ├── ConstructionKit/         # CK model YAML (existing)
   └── Blueprints/
       └── System.Communication/
           ├── blueprint.yaml   # blueprintId: System.Communication-1.0.0
           └── seed-data/entities.yaml
   ```

2. Add the folder to the project's MSBuild item set so the `BlueprintEmbed` task (shipped in the `Meshmakers.Octo.ConstructionKit.MsBuildTasks` NuGet) discovers it:

   ```xml
   <ItemGroup>
       <BlueprintFolder Visible="false" Include="$(MSBuildProjectDirectory)\Blueprints" />
   </ItemGroup>
   ```

   At build time the task validates each `blueprint.yaml` against `blueprint-meta.schema.json`, registers every file as an `EmbeddedResource` with a deterministic `LogicalName`, and emits an `obj/<Config>/<TFM>/octo-blueprints/blueprints-cache.json` inventory.

3. The `BlueprintSourceGenerator` (shipped in the `Meshmakers.Octo.ConstructionKit.SourceGeneration` NuGet) consumes the cache via `AdditionalFiles` and emits, per blueprint version:
   - an `IBlueprintEmbeddedSource` implementation under `{RootNamespace}.Generated.Blueprints.{Name}.v{Major}`
   - a DI extension method `AddBlueprint{Name}V{Major}(this IServiceCollection)` under `Microsoft.Extensions.DependencyInjection`.

4. The consuming service registers the embedded source with one line per blueprint and lets the engine discover them through the always-registered `EmbeddedResourceBlueprintCatalog`:

   ```csharp
   services.AddRuntimeEngine();                       // registers IBlueprintService + the catalog
   services.AddBlueprintSystemCommunicationV1();      // generated extension
   ```

5. To apply (or re-apply) a service-managed blueprint per tenant, call `IBlueprintService.ApplyBlueprintAsync(tenantId, new BlueprintId("System.Communication-1.0.0"))` — typically on tenant Enable and again on tenant startup. `ApplyBlueprintAsync` is idempotent at the same version; bumping the embedded version is enough to roll every tenant forward on the next startup.

The convention for picking what to embed:
- `System.*` blueprints (production base, service-managed) → embed in the service's CK-model NuGet.
- Demo / sample / opt-in blueprints → ship through a regular catalog (LocalFileSystem, GitHub) so admins decide per tenant.

## GitHub Catalog Layout

```
blueprints/v1/
├── catalog.json                                 # Root catalog index
└── m/                                           # First letter of blueprint name (lowercase)
    └── MyBlueprint/
        ├── catalog.json                         # Library catalog (one entry per major version)
        └── 1/
            ├── catalog.json                     # Version catalog (list of versions)
            └── MyBlueprint-1.0.0/
                ├── blueprint.yaml
                ├── seed-data/
                └── migrations/
```

The three `catalog.json` levels are generated by the `Publish` flow on the engine side — application code talks to `IBlueprintCatalogManager`, not to the catalog files directly.

**`octo-bpm publish` and existing versions.** `octo-bpm -c publish -p <dir> -c <catalog> [-f]` checks whether the version already exists in the **target catalog only** (`IBlueprintCatalogManager.IsExistingAsync(catalogName, blueprintId)`). A version that exists only in another catalog (for example Private) does not block the publish to the requested catalog, so the Private and Public legs of a release publish are independent. An existing version in the target catalog is refused with `Blueprint '<id>' already exists in catalog '<catalog>'. Use --force to replace` (the pipeline templates match the text `already exists in catalog`) and `-f` still replaces it; exit codes are unchanged. The catalog-wide `IsExistingAsync(blueprintId)` keeps its "any readable catalog" meaning for resolution and reads.

`GitHubBlueprintCatalog.GetAsync` caches the parsed `blueprint.yaml` per `BlueprintId` in memory (published versions are immutable), so repeated lookups — e.g. resolving dependencies for a listing — cost one HTTP GET per blueprint and process. Failures are never cached; the entries are dropped on `Publish` / `Unpublish` / `UnpublishAllVersions` of that catalog. Callers receive a copy, not the cached instance.

## CLI (octo-cli)

Runtime blueprint operations against a tenant service are handled by `octo-cli`. The relevant commands live under `Asset/Blueprints/`:

| Command                       | Purpose                                                                |
|-------------------------------|------------------------------------------------------------------------|
| `ListBlueprints`              | List blueprints available across configured catalogs.                  |
| `InstallBlueprint`            | Apply a blueprint to the active tenant. `-f` re-applies (upsert).      |
| `GetBlueprintHistory`         | Show the application history for the active tenant.                    |
| `ListBlueprintInstallations`  | List blueprints currently installed on the tenant.                     |
| `PreviewBlueprintUpdate`      | Preview the diff for a target version + mode (Safe/Merge/Full).        |
| `UpdateBlueprint`             | Apply an update. `-m <mode>`, `-dr` (dry-run), `-nb` (no backup).      |
| `UninstallBlueprint`          | Uninstall a blueprint. `-c` to cascade-uninstall dependents.           |

See `octo-cli/docs/cli-usage-examples.md`, "Blueprints", for the exact argument forms.

## Best Practices

1. **Small, focused blueprints.** One blueprint per domain/feature. Compose via `blueprintDependencies`, not by bundling unrelated entities.
2. **Use version ranges for dependencies.** `[1.0,)` keeps things flexible; pinning exact versions is fine for `blueprintId` but rarely helpful in dependencies.
3. **Sparse seed data.** Ship essential bootstrap data only — no test data, no per-customer specifics.
4. **Lock managed entities.** Default `rtBlueprintLocked` is `true`; only override to `false` when you genuinely intend the user to take ownership immediately. An unlocked seed entity is created once and then belongs to the tenant: no update changes it and none brings it back after a delete. Keep entities the product needs (the rules a feature depends on) locked and unlock only defaults the tenant is meant to edit or remove.
5. **Migration scripts for breaking changes.** Schema renames, deletes, and value transformations need an explicit script. Additive changes work via Merge alone.
6. **Test with `-dr`.** Use `UpdateBlueprint -dr` (dry-run) before applying to production tenants.
7. **Keep backups.** By default an update saves nothing of what it overwrites. Take a tenant dump before an update that the preview calls not reversible.
