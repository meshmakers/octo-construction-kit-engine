using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Blueprints;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>
/// AB#11302: keeps the blueprint snapshots of a tenant as <c>System/BlueprintBackup</c> entities in the tenant itself, so
/// they are deleted with the tenant and travel with its dump.
/// </summary>
/// <remarks>
/// A snapshot is one header document (metadata) and its part documents (entities), written in one transaction. The
/// parts have the blueprint name <c>&lt;blueprint&gt;#&lt;id of the header&gt;</c>, so listing the snapshots does not load
/// them. The document <c>&lt;blueprint&gt;#lock</c> has an rtId derived from the blueprint name: only one update can insert it.
/// The content is never logged.
/// </remarks>
public sealed class EntityBlueprintSnapshotStore : IBlueprintSnapshotStore
{
    private static readonly RtCkId<CkTypeId> BackupCkTypeId = new("System", "BlueprintBackup");

    private const char NameSeparator = '#';

    private const int LockAttempts = 5;

    private const string AttrBlueprintName = "BlueprintName";
    private const string AttrBlueprintVersion = "BlueprintVersion";
    private const string AttrCreatedAt = "CreatedAt";
    private const string AttrSnapshotJson = "SnapshotJson";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly IRuntimeRepositoryProvider _repositoryProvider;
    private readonly BlueprintSnapshotOptions _options;
    private readonly ILogger<EntityBlueprintSnapshotStore> _logger;

    /// <summary>Creates the store.</summary>
    public EntityBlueprintSnapshotStore(IRuntimeRepositoryProvider repositoryProvider,
        IOptions<BlueprintSnapshotOptions> options, ILogger<EntityBlueprintSnapshotStore> logger)
    {
        _repositoryProvider = repositoryProvider;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>The stored JSON of one document: a header, a part or a lock.</summary>
    private sealed class StoredDocument
    {
        public BlueprintSnapshot? Header { get; set; }

        public string? HeaderId { get; set; }

        public int PartIndex { get; set; }

        public List<JsonElement>? Entities { get; set; }

        public string? LockToken { get; set; }

        public DateTime? LockedUntil { get; set; }
    }

    /// <inheritdoc />
    public void EnsureStorable(BlueprintSnapshot snapshot) => Split(snapshot);

    /// <inheritdoc />
    public async Task<string> SaveAsync(string tenantId, BlueprintSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var parts = Split(snapshot);
        snapshot.PartCount = parts.Count;
        snapshot.EntityCount = snapshot.Entities.Count;
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);

        var id = await InTransactionAsync(repository, async session =>
        {
            // A snapshot saved before is replaced as a whole and keeps its id.
            var header = snapshot.Id.Length > 0 ? new OctoObjectId(snapshot.Id) : OctoObjectId.GenerateNewId();
            var headerId = header.ToString()!;
            if (snapshot.Id.Length > 0)
            {
                await DeleteSnapshotAsync(repository, session, snapshot.BlueprintName, headerId).ConfigureAwait(false);
            }

            await InsertAsync(repository, session, header, snapshot.BlueprintName, snapshot.FromVersion, snapshot.CreatedAt,
                new StoredDocument { Header = snapshot }).ConfigureAwait(false);
            for (var i = 0; i < parts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await InsertAsync(repository, session, OctoObjectId.GenerateNewId(), PartName(snapshot.BlueprintName, headerId),
                    snapshot.FromVersion, snapshot.CreatedAt,
                    new StoredDocument { HeaderId = headerId, PartIndex = i, Entities = parts[i] }).ConfigureAwait(false);
            }

            return headerId;
        }).ConfigureAwait(false);

        snapshot.Id = id;
        _logger.LogInformation(
            "Saved blueprint snapshot {SnapshotId} of tenant {TenantId}: {Blueprint} {From} -> {To}, {Count} entities in {Parts} part(s)",
            id, tenantId, snapshot.BlueprintName, snapshot.FromVersion, snapshot.ToVersion, snapshot.EntityCount, parts.Count);
        return id;
    }

    /// <inheritdoc />
    public async Task<string?> TryLockAsync(string tenantId, string blueprintName, CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        for (var attempt = 1;; attempt++)
        {
            if (await IsLockedAsync(repository, blueprintName).ConfigureAwait(false))
            {
                return null;
            }

            try
            {
                var token = Guid.NewGuid().ToString("N");
                await InsertLockAsync(repository, blueprintName, token).ConfigureAwait(false);
                return token;
            }
            catch (Exception e) when (e is not OperationCanceledException && attempt < LockAttempts)
            {
                // The database may refuse the second of two at once before the lock of the first is visible: look again.
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Task InsertLockAsync(IRuntimeRepository repository, string blueprintName, string token) =>
        InTransactionAsync(repository, async session =>
        {
            // Replaces the lock of a crashed update. Of two that do so at once, the database refuses one.
            foreach (var document in await ReadDocumentsAsync(repository, session, LockName(blueprintName))
                         .ConfigureAwait(false))
            {
                if (IsRunning(document.Content))
                {
                    throw new InvalidOperationException($"Blueprint '{blueprintName}' is locked.");
                }

                await DeleteAsync(repository, session, document.Entity).ConfigureAwait(false);
            }

            await InsertAsync(repository, session, LockId(blueprintName), LockName(blueprintName), string.Empty,
                DateTime.UtcNow, NewLock(token)).ConfigureAwait(false);
            return true;
        });

    /// <inheritdoc />
    public async Task<bool> RenewLockAsync(string tenantId, string blueprintName, string token,
        CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return await InTransactionAsync(repository, async session =>
        {
            var held = (await ReadDocumentsAsync(repository, session, LockName(blueprintName)).ConfigureAwait(false))
                .FirstOrDefault(d => d.Content.LockToken == token);
            if (held.Entity == null)
            {
                return false;
            }

            held.Entity.SetAttributeValue(AttrSnapshotJson, AttributeValueTypesDto.String,
                JsonSerializer.Serialize(NewLock(token), JsonOptions));
            await repository.UpdateOneRtEntityByIdAsync(session, BackupCkTypeId, held.Entity.RtId, held.Entity)
                .ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ReleaseLockAsync(string tenantId, string blueprintName, string token,
        CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        await InTransactionAsync(repository, async session =>
        {
            foreach (var document in await ReadDocumentsAsync(repository, session, LockName(blueprintName)).ConfigureAwait(false))
            {
                if (document.Content.LockToken == token)
                {
                    await DeleteAsync(repository, session, document.Entity).ConfigureAwait(false);
                }
            }

            return true;
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task MarkCompletedAsync(string tenantId, string snapshotId, CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        await InTransactionAsync(repository, async session =>
        {
            var document = await ReadHeaderAsync(repository, session, snapshotId).ConfigureAwait(false)
                           ?? throw new InvalidOperationException($"Blueprint snapshot '{snapshotId}' does not exist.");
            document.Content.Header!.State = BlueprintSnapshotState.Completed;
            document.Entity.SetAttributeValue(AttrSnapshotJson, AttributeValueTypesDto.String,
                JsonSerializer.Serialize(document.Content, JsonOptions));
            await repository.UpdateOneRtEntityByIdAsync(session, BackupCkTypeId, document.Entity.RtId, document.Entity)
                .ConfigureAwait(false);
            return true;
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BlueprintSnapshot>> ListAsync(string tenantId, string? blueprintName = null,
        CancellationToken cancellationToken = default)
    {
        var repository = await _repositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            return [];
        }

        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        return Headers(await ReadDocumentsAsync(repository, session, blueprintName).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public async Task<BlueprintSnapshot?> GetAsync(string tenantId, string snapshotId,
        CancellationToken cancellationToken = default)
    {
        var repository = await _repositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        if (repository == null)
        {
            return null;
        }

        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        if (await ReadHeaderAsync(repository, session, snapshotId).ConfigureAwait(false) is not { } header)
        {
            return null;
        }

        var snapshot = Headers([header]).Single();
        var parts = (await ReadDocumentsAsync(repository, session, PartName(snapshot.BlueprintName, snapshotId))
            .ConfigureAwait(false)).OrderBy(d => d.Content.PartIndex).ToList();
        if (parts.Count != snapshot.PartCount)
        {
            throw new InvalidOperationException(
                $"Blueprint snapshot '{snapshotId}' is incomplete: {parts.Count} of {snapshot.PartCount} parts exist.");
        }

        snapshot.Entities = parts.SelectMany(p => p.Content.Entities ?? [])
            .Select(e => e.Deserialize<BlueprintSnapshotEntity>(JsonOptions)!)
            .ToList();
        return snapshot;
    }

    /// <inheritdoc />
    public async Task<int> PruneAsync(string tenantId, string blueprintName, int keep,
        CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        return await InTransactionAsync(repository, async session =>
        {
            var old = Headers(await ReadDocumentsAsync(repository, session, blueprintName).ConfigureAwait(false))
                .Skip(Math.Max(0, keep)).ToList();
            foreach (var header in old)
            {
                await DeleteSnapshotAsync(repository, session, blueprintName, header.Id).ConfigureAwait(false);
            }

            return old.Count;
        }).ConfigureAwait(false);
    }

    /// <summary>The entities in parts that each fit into one document.</summary>
    private List<List<JsonElement>> Split(BlueprintSnapshot snapshot)
    {
        // Room for the envelope around the entities of a part.
        var partLimit = _options.MaxDocumentBytes - 1024;
        var parts = new List<List<JsonElement>>();
        long total = 0;
        long current = 0;
        foreach (var entity in snapshot.Entities)
        {
            var element = JsonSerializer.SerializeToElement(entity, JsonOptions);
            var size = Encoding.UTF8.GetByteCount(element.GetRawText()) + 1;
            if (size > partLimit)
            {
                throw new BlueprintSnapshotTooLargeException(
                    $"Entity '{entity.RtId}' ({entity.CkTypeId}) needs {size} bytes in the backup; one document may hold {partLimit}.");
            }

            total += size;
            if (total > _options.MaxTotalBytes)
            {
                throw new BlueprintSnapshotTooLargeException(
                    $"The backup of {snapshot.Entities.Count} entities is larger than the limit of {_options.MaxTotalBytes} bytes.");
            }

            if (parts.Count == 0 || current + size > partLimit)
            {
                parts.Add([]);
                current = 0;
            }

            parts[^1].Add(element);
            current += size;
        }

        return parts;
    }

    private static List<BlueprintSnapshot> Headers(IEnumerable<(RtEntity Entity, StoredDocument Content)> documents) =>
        documents.Where(d => d.Content.Header != null)
            .Select(d =>
            {
                d.Content.Header!.Id = d.Entity.RtId.ToString()!;
                return d.Content.Header;
            })
            .OrderByDescending(h => h.CreatedAt)
            .ThenByDescending(h => h.Id, StringComparer.Ordinal)
            .ToList();

    private static string PartName(string blueprintName, string headerId) => $"{blueprintName}{NameSeparator}{headerId}";

    private static string LockName(string blueprintName) => $"{blueprintName}{NameSeparator}lock";

    private static OctoObjectId LockId(string blueprintName) => new(Convert.ToHexString(
        SHA256.HashData(Encoding.UTF8.GetBytes(LockName(blueprintName))))[..24].ToLowerInvariant());

    private StoredDocument NewLock(string token) => new()
    {
        LockToken = token, LockedUntil = DateTime.UtcNow.AddMinutes(Math.Max(1, _options.LockMinutes))
    };

    private static bool IsRunning(StoredDocument held) => held.LockedUntil > DateTime.UtcNow;

    private async Task<bool> IsLockedAsync(IRuntimeRepository repository, string blueprintName)
    {
        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        return (await ReadDocumentsAsync(repository, session, LockName(blueprintName)).ConfigureAwait(false))
            .Any(d => IsRunning(d.Content));
    }

    private async Task DeleteSnapshotAsync(IRuntimeRepository repository, IOctoSession session, string blueprintName,
        string headerId)
    {
        var parts = await ReadDocumentsAsync(repository, session, PartName(blueprintName, headerId)).ConfigureAwait(false);
        foreach (var part in parts)
        {
            await DeleteAsync(repository, session, part.Entity).ConfigureAwait(false);
        }

        await repository.DeleteOneRtEntityByRtIdAsync(session, BackupCkTypeId, new OctoObjectId(headerId), DeleteOptions.Erase)
            .ConfigureAwait(false);
    }

    private async Task<(RtEntity Entity, StoredDocument Content)?> ReadHeaderAsync(IRuntimeRepository repository,
        IOctoSession session, string snapshotId)
    {
        var resultSet = await repository.GetRtEntitiesByIdAsync(session, BackupCkTypeId, [new OctoObjectId(snapshotId)],
            RtEntityQueryOptions.Create()).ConfigureAwait(false);
        var documents = Parse(repository.TenantId, resultSet.Items).Where(d => d.Content.Header != null).ToList();
        return documents.Count == 0 ? null : documents[0];
    }

    /// <summary>The documents with this blueprint name, or the headers of all blueprints.</summary>
    private async Task<List<(RtEntity Entity, StoredDocument Content)>> ReadDocumentsAsync(IRuntimeRepository repository,
        IOctoSession session, string? blueprintName)
    {
        var options = RtEntityQueryOptions.Create();
        if (blueprintName != null)
        {
            options.Field(AttrBlueprintName, FieldFilterOperator.Equals, blueprintName);
        }
        else
        {
            options.Field(AttrBlueprintName, FieldFilterOperator.MatchRegEx, $"^[^{NameSeparator}]*$");
        }

        var resultSet = await repository.GetRtEntitiesByTypeAsync(session, BackupCkTypeId, options).ConfigureAwait(false);
        return Parse(repository.TenantId, resultSet.Items);
    }

    private List<(RtEntity Entity, StoredDocument Content)> Parse(string tenantId, IEnumerable<RtEntity> entities)
    {
        var documents = new List<(RtEntity, StoredDocument)>();
        foreach (var entity in entities)
        {
            StoredDocument? content = null;
            try
            {
                content = JsonSerializer.Deserialize<StoredDocument>(
                    entity.GetAttributeStringValueOrDefault(AttrSnapshotJson) ?? "{}", JsonOptions);
            }
            catch (JsonException)
            {
                // Reported below without the exception: its text may quote the content.
            }

            if (content == null || (content.Header == null && content.HeaderId == null && content.LockToken == null)
                                || content.Header?.FormatVersion > BlueprintSnapshot.CurrentFormatVersion)
            {
                _logger.LogWarning("Blueprint backup {RtId} of tenant {TenantId} has an unknown format and is ignored",
                    entity.RtId, tenantId);
                continue;
            }

            documents.Add((entity, content));
        }

        return documents;
    }

    private static async Task InsertAsync(IRuntimeRepository repository, IOctoSession session, OctoObjectId id, string name,
        string version, DateTime createdAt, StoredDocument content)
    {
        var entity = await repository.CreateTransientRtEntityByRtCkIdAsync(BackupCkTypeId).ConfigureAwait(false);
        entity.RtId = id;
        entity.SetAttributeValue(AttrBlueprintName, AttributeValueTypesDto.String, name);
        entity.SetAttributeValue(AttrBlueprintVersion, AttributeValueTypesDto.String, version);
        entity.SetAttributeValue(AttrCreatedAt, AttributeValueTypesDto.DateTime, createdAt);
        entity.SetAttributeValue(AttrSnapshotJson, AttributeValueTypesDto.String,
            JsonSerializer.Serialize(content, JsonOptions));
        await repository.InsertOneRtEntityAsync(session, BackupCkTypeId, entity).ConfigureAwait(false);
    }

    private static Task DeleteAsync(IRuntimeRepository repository, IOctoSession session, RtEntity entity) =>
        repository.DeleteOneRtEntityByRtIdAsync(session, BackupCkTypeId, entity.RtId, DeleteOptions.Erase);

    private async Task<IRuntimeRepository> GetRepositoryAsync(string tenantId, CancellationToken cancellationToken) =>
        await _repositoryProvider.GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException($"No runtime repository available for tenant '{tenantId}'.");

    private static async Task<T> InTransactionAsync<T>(IRuntimeRepository repository, Func<IOctoSession, Task<T>> action)
    {
        using var session = await repository.GetSessionAsync().ConfigureAwait(false);
        session.StartTransaction();
        try
        {
            var result = await action(session).ConfigureAwait(false);
            await session.CommitTransactionAsync().ConfigureAwait(false);
            return result;
        }
        catch
        {
            try
            {
                await session.AbortTransactionAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The server may have aborted the transaction already; the first failure is the one to report.
            }

            throw;
        }
    }
}
