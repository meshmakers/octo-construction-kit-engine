using System.Text.Json;
using System.Text.Json.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Contracts.Blueprints;

/// <summary>
/// AB#11302: the values a blueprint update overwrites, saved before its first change as <c>System/BlueprintBackup</c>.
/// This is the stored format; a change of it needs a new <see cref="CurrentFormatVersion" />.
/// </summary>
/// <remarks>
/// The content may hold personal data and encrypted secrets of the tenant: it is never logged and no generic read path
/// returns it (<see cref="WithheldAttributeValues" />).
/// </remarks>
public sealed class BlueprintSnapshot
{
    /// <summary>The format version this engine writes.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>Format version of the stored JSON.</summary>
    public int FormatVersion { get; set; } = CurrentFormatVersion;

    /// <summary>Id of the snapshot: the rtId of its first document. Set by the store.</summary>
    [JsonIgnore]
    public string Id { get; set; } = string.Empty;

    /// <summary>Name of the blueprint (without version).</summary>
    public string BlueprintName { get; set; } = string.Empty;

    /// <summary>Version in effect before the update; the version a rollback leads to.</summary>
    public string FromVersion { get; set; } = string.Empty;

    /// <summary>Version the update installs.</summary>
    public string ToVersion { get; set; } = string.Empty;

    /// <summary>The update mode, or <c>Install</c> for an install over an installed version.</summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>When the snapshot was taken (UTC).</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>Whether the update it belongs to finished.</summary>
    public BlueprintSnapshotState State { get; set; }

    /// <summary>Versions of the CK models the update declares, before it (model name to version).</summary>
    public Dictionary<string, string> CkModelsBefore { get; set; } = [];

    /// <summary>Versions of the same CK models after the update.</summary>
    public Dictionary<string, string> CkModelsAfter { get; set; } = [];

    /// <summary>Whether the update can be undone.</summary>
    public BlueprintReversibility Reversibility { get; set; } = new();

    /// <summary>Number of documents the entities are stored in, besides the first one.</summary>
    public int PartCount { get; set; }

    /// <summary>Number of entities, also when <see cref="Entities" /> was not loaded.</summary>
    public int EntityCount { get; set; }

    /// <summary>The entities the update adds, changes or deletes.</summary>
    [JsonIgnore]
    public List<BlueprintSnapshotEntity> Entities { get; set; } = [];
}

/// <summary>State of the update a snapshot belongs to.</summary>
public enum BlueprintSnapshotState
{
    /// <summary>Taken; the update has not finished (it runs or it failed).</summary>
    Pending = 0,

    /// <summary>The update finished.</summary>
    Completed = 1
}

/// <summary>What the update does with an entity of a snapshot.</summary>
public enum BlueprintSnapshotAction
{
    /// <summary>The entity exists and is written.</summary>
    Changed = 0,

    /// <summary>The entity does not exist before the update.</summary>
    Added = 1,

    /// <summary>The update deletes the entity; it is saved whole.</summary>
    Deleted = 2
}

/// <summary>One entity of a <see cref="BlueprintSnapshot" />.</summary>
public sealed class BlueprintSnapshotEntity
{
    /// <summary>CK type (runtime id).</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>The rtId.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Well-known name before the update (an added entity: the one the update writes).</summary>
    public string? WellKnownName { get; set; }

    /// <summary>What the update does with the entity.</summary>
    public BlueprintSnapshotAction Action { get; set; }

    /// <summary>
    /// State of the entity before the update when it was not active (an entity the tenant archived). The import writes the
    /// state of the seed, so such an entity is active afterwards. Null for an active or an added entity.
    /// </summary>
    public RtState? StateBefore { get; set; }

    /// <summary>Creation time of a deleted entity, so it can be created again as it was.</summary>
    public DateTime? CreatedAt { get; set; }

    /// <summary>The attributes the update changes (a deleted entity: all it holds).</summary>
    public List<BlueprintSnapshotAttribute> Attributes { get; set; } = [];

    /// <summary>The associations the update adds, replaces or removes with the entity.</summary>
    public List<BlueprintSnapshotAssociation> Associations { get; set; } = [];
}

/// <summary>One attribute of a <see cref="BlueprintSnapshotEntity" />.</summary>
public sealed class BlueprintSnapshotAttribute
{
    /// <summary>Attribute name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Whether the entity held the attribute before the update. Tells an absent value from a stored null.</summary>
    public bool HadValue { get; set; }

    /// <summary>The value before the update, in transport shape.</summary>
    public JsonElement? Before { get; set; }

    /// <summary>Whether the update writes the attribute (false for a deleted entity).</summary>
    public bool IsWritten { get; set; }

    /// <summary>
    /// The value the update writes, in transport shape. Secret members of a record are left out: the import keeps the
    /// stored secret, so what it writes there is not known from the seed.
    /// </summary>
    public JsonElement? Written { get; set; }

    /// <summary>
    /// True when the value must not be shown: a Secret (its encrypted value is kept as stored), or an attribute no
    /// generic read path returns. Readers report only that a value is set.
    /// </summary>
    public bool IsProtected { get; set; }

    /// <summary>
    /// True when the stored value could not be saved whole: a secret still stored as plain text, or the file of a deleted
    /// entity.
    /// </summary>
    public bool IsOmitted { get; set; }
}

/// <summary>One association of a <see cref="BlueprintSnapshotEntity" />.</summary>
public sealed class BlueprintSnapshotAssociation
{
    /// <summary>Association role (runtime id).</summary>
    public string RoleId { get; set; } = string.Empty;

    /// <summary>CK type of the origin.</summary>
    public string OriginCkTypeId { get; set; } = string.Empty;

    /// <summary>rtId of the origin.</summary>
    public string OriginRtId { get; set; } = string.Empty;

    /// <summary>CK type of the target.</summary>
    public string TargetCkTypeId { get; set; } = string.Empty;

    /// <summary>rtId of the target.</summary>
    public string TargetRtId { get; set; } = string.Empty;

    /// <summary>Whether the association existed before the update.</summary>
    public bool ExistedBefore { get; set; }

    /// <summary>Whether the association exists after the update.</summary>
    public bool ExistsAfter { get; set; }
}

/// <summary>AB#11302: whether a blueprint update can be undone, with one reason per cause.</summary>
public sealed class BlueprintReversibility
{
    /// <summary>True when nothing speaks against undoing the update.</summary>
    public bool IsReversible => Reasons.Count == 0;

    /// <summary>The causes why it cannot be undone.</summary>
    public List<BlueprintIrreversibleReason> Reasons { get; set; } = [];
}

/// <summary>One cause why an update cannot be undone.</summary>
public sealed class BlueprintIrreversibleReason
{
    /// <summary>The cause.</summary>
    public BlueprintIrreversibleCause Cause { get; set; }

    /// <summary>What it concerns (CK model, archive, blueprint); never a value of the tenant.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Explanation for the operator.</summary>
    public string Message { get; set; } = string.Empty;
}

/// <summary>Causes why an update cannot be undone.</summary>
public enum BlueprintIrreversibleCause
{
    /// <summary>A CK model migration of the update changes data.</summary>
    CkMigration = 0,

    /// <summary>The update runs a migration script of the blueprint.</summary>
    MigrationMode = 1,

    /// <summary>An archive with a table changes in a way that cannot be changed back.</summary>
    ArchiveChange = 2,

    /// <summary>The previous blueprint version does not accept a CK model that stays installed.</summary>
    PreviousVersionRejectsCkModel = 3,

    /// <summary>The previous blueprint version cannot be read, so nothing can be said about it.</summary>
    PreviousVersionUnavailable = 4,

    /// <summary>The backup is larger than the limit.</summary>
    SnapshotTooLarge = 5,

    /// <summary>The caller chose to update without a backup.</summary>
    NoSnapshot = 6
}

/// <summary>Whether a blueprint operation saves the values it overwrites.</summary>
public enum BlueprintSnapshotMode
{
    /// <summary>No snapshot is taken and nothing is judged; an update and its preview say that there is no way back.</summary>
    Off = 0,

    /// <summary>Without a snapshot the operation stops before its first change.</summary>
    Required = 1,

    /// <summary>The caller accepts an operation without a snapshot when none can be taken; the result says so.</summary>
    AllowWithout = 2
}

/// <summary>Limits of the blueprint snapshots, configuration section <see cref="SectionName" />.</summary>
public sealed class BlueprintSnapshotOptions
{
    /// <summary>Configuration section.</summary>
    public const string SectionName = "BlueprintSnapshots";

    /// <summary>How many snapshots are kept per blueprint and tenant (at least one).</summary>
    public int KeepPerBlueprint { get; set; } = 5;

    /// <summary>Largest JSON of one document in bytes; MongoDB refuses documents above 16 MB.</summary>
    public int MaxDocumentBytes { get; set; } = 15_000_000;

    /// <summary>Largest snapshot in bytes over all its documents.</summary>
    public long MaxTotalBytes { get; set; } = 150_000_000;

    /// <summary>
    /// After how many minutes an update that neither ended nor went on is taken for crashed, so that the next one may run.
    /// </summary>
    public int LockMinutes { get; set; } = 30;
}

/// <summary>Error codes of an operation that stopped because of its backup.</summary>
public static class BlueprintSnapshotErrorCodes
{
    /// <summary>The backup could not be read or saved.</summary>
    public const string Failed = "BLUEPRINT_SNAPSHOT_FAILED";

    /// <summary>The backup is larger than the limit.</summary>
    public const string TooLarge = "BLUEPRINT_SNAPSHOT_TOO_LARGE";

    /// <summary>Another update of the same blueprint runs on the tenant; refused whatever the snapshot mode.</summary>
    public const string Running = "BLUEPRINT_UPDATE_RUNNING";
}

/// <summary>An attribute whose value is neither saved nor restorable; its value is never part of it.</summary>
public sealed class BlueprintNotRestorableAttribute
{
    /// <summary>rtId of the entity.</summary>
    public string EntityId { get; set; } = string.Empty;

    /// <summary>CK type of the entity.</summary>
    public string CkTypeId { get; set; } = string.Empty;

    /// <summary>Well-known name of the entity.</summary>
    public string? EntityWellKnownName { get; set; }

    /// <summary>The attribute.</summary>
    public string AttributeName { get; set; } = string.Empty;
}

/// <summary>The backup of one blueprint an install changed.</summary>
public sealed class BlueprintSnapshotReference
{
    /// <summary>Id of the snapshot; null when none was saved.</summary>
    public string? SnapshotId { get; set; }

    /// <summary>Name of the blueprint.</summary>
    public string BlueprintName { get; set; } = string.Empty;

    /// <summary>Whether the change of this blueprint can be undone.</summary>
    public BlueprintReversibility Reversibility { get; set; } = new();
}

/// <summary>The snapshot is larger than <see cref="BlueprintSnapshotOptions" /> allows.</summary>
public sealed class BlueprintSnapshotTooLargeException(string message) : Exception(message);

/// <summary>Stores the blueprint snapshots of a tenant in the tenant itself.</summary>
public interface IBlueprintSnapshotStore
{
    /// <summary>Checks the size without writing anything.</summary>
    /// <exception cref="BlueprintSnapshotTooLargeException">The snapshot is too large.</exception>
    void EnsureStorable(BlueprintSnapshot snapshot);

    /// <summary>Writes all documents of the snapshot in one transaction and returns its id.</summary>
    /// <exception cref="BlueprintSnapshotTooLargeException">The snapshot is too large; nothing was written.</exception>
    Task<string> SaveAsync(string tenantId, BlueprintSnapshot snapshot, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserves the blueprint of the tenant for one update, so two updates never mix their snapshots. Returns the token of
    /// the reservation, or null when another update holds it.
    /// </summary>
    Task<string?> TryLockAsync(string tenantId, string blueprintName, CancellationToken cancellationToken = default);

    /// <summary>Extends the reservation; false when it was lost to another update.</summary>
    Task<bool> RenewLockAsync(string tenantId, string blueprintName, string token, CancellationToken cancellationToken = default);

    /// <summary>Ends the reservation when <paramref name="token" /> still holds it.</summary>
    Task ReleaseLockAsync(string tenantId, string blueprintName, string token, CancellationToken cancellationToken = default);

    /// <summary>Marks the update of a snapshot as finished.</summary>
    Task MarkCompletedAsync(string tenantId, string snapshotId, CancellationToken cancellationToken = default);

    /// <summary>The snapshots without their entities, newest first.</summary>
    Task<IReadOnlyList<BlueprintSnapshot>> ListAsync(string tenantId, string? blueprintName = null,
        CancellationToken cancellationToken = default);

    /// <summary>One snapshot with its entities, or null.</summary>
    Task<BlueprintSnapshot?> GetAsync(string tenantId, string snapshotId, CancellationToken cancellationToken = default);

    /// <summary>Deletes all but the newest <paramref name="keep" /> snapshots of a blueprint; returns how many.</summary>
    Task<int> PruneAsync(string tenantId, string blueprintName, int keep, CancellationToken cancellationToken = default);
}
