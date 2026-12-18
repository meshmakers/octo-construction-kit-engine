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
/// documents of one snapshot share blueprint name and creation time; a part names its header. The content is never logged.
/// </remarks>
public sealed class EntityBlueprintSnapshotStore : IBlueprintSnapshotStore
{
    private static readonly RtCkId<CkTypeId> BackupCkTypeId = new("System", "BlueprintBackup");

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

    /// <summary>The stored JSON of one document: a header or a part, never both.</summary>
    private sealed class StoredDocument
    {
        public BlueprintSnapshot? Header { get; set; }

        public string? HeaderId { get; set; }

        public int PartIndex { get; set; }

        public List<JsonElement>? Entities { get; set; }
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
            // A snapshot saved before is replaced as a whole.
            if (snapshot.Id.Length > 0)
            {
                foreach (var document in await ReadDocumentsAsync(repository, session, snapshot.BlueprintName)
                             .ConfigureAwait(false))
                {
                    if (document.Entity.RtId.ToString() == snapshot.Id || document.Content.HeaderId == snapshot.Id)
                    {
                        await DeleteAsync(repository, session, document.Entity).ConfigureAwait(false);
                    }
                }
            }

            var header = await InsertAsync(repository, session, snapshot, new StoredDocument { Header = snapshot })
                .ConfigureAwait(false);
            var headerId = header.RtId.ToString()!;
            for (var i = 0; i < parts.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await InsertAsync(repository, session, snapshot,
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
    public async Task MarkCompletedAsync(string tenantId, string snapshotId, CancellationToken cancellationToken = default)
    {
        var repository = await GetRepositoryAsync(tenantId, cancellationToken).ConfigureAwait(false);
        await InTransactionAsync(repository, async session =>
        {
            var document = (await ReadDocumentsAsync(repository, session, null).ConfigureAwait(false))
                .FirstOrDefault(d => d.Content.Header != null && d.Entity.RtId.ToString() == snapshotId);
            if (document.Entity == null)
            {
                throw new InvalidOperationException($"Blueprint snapshot '{snapshotId}' does not exist.");
            }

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
        var documents = await ReadDocumentsAsync(repository, session, null).ConfigureAwait(false);
        var snapshot = Headers(documents).FirstOrDefault(h => h.Id == snapshotId);
        if (snapshot == null)
        {
            return null;
        }

        var parts = documents.Where(d => d.Content.HeaderId == snapshotId).OrderBy(d => d.Content.PartIndex).ToList();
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
            var documents = await ReadDocumentsAsync(repository, session, blueprintName).ConfigureAwait(false);
            var headers = Headers(documents);
            var kept = headers.Take(Math.Max(0, keep)).Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var document in documents)
            {
                if (!kept.Contains(document.Content.HeaderId ?? document.Entity.RtId.ToString()!))
                {
                    await DeleteAsync(repository, session, document.Entity).ConfigureAwait(false);
                }
            }

            return headers.Count - kept.Count;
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

    private async Task<List<(RtEntity Entity, StoredDocument Content)>> ReadDocumentsAsync(IRuntimeRepository repository,
        IOctoSession session, string? blueprintName)
    {
        var options = RtEntityQueryOptions.Create();
        if (blueprintName != null)
        {
            options.Field(AttrBlueprintName, FieldFilterOperator.Equals, blueprintName);
        }

        var resultSet = await repository.GetRtEntitiesByTypeAsync(session, BackupCkTypeId, options).ConfigureAwait(false);
        var documents = new List<(RtEntity, StoredDocument)>();
        foreach (var entity in resultSet.Items)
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

            if (content == null || (content.Header == null && content.HeaderId == null)
                                || content.Header?.FormatVersion > BlueprintSnapshot.CurrentFormatVersion)
            {
                _logger.LogWarning("Blueprint backup {RtId} of tenant {TenantId} has an unknown format and is ignored",
                    entity.RtId, repository.TenantId);
                continue;
            }

            documents.Add((entity, content));
        }

        return documents;
    }

    private static async Task<RtEntity> InsertAsync(IRuntimeRepository repository, IOctoSession session,
        BlueprintSnapshot snapshot, StoredDocument content)
    {
        var entity = await repository.CreateTransientRtEntityByRtCkIdAsync(BackupCkTypeId).ConfigureAwait(false);
        if (entity.RtId.Equals(OctoObjectId.Empty))
        {
            entity.RtId = OctoObjectId.GenerateNewId();
        }

        entity.SetAttributeValue(AttrBlueprintName, AttributeValueTypesDto.String, snapshot.BlueprintName);
        entity.SetAttributeValue(AttrBlueprintVersion, AttributeValueTypesDto.String, snapshot.FromVersion);
        entity.SetAttributeValue(AttrCreatedAt, AttributeValueTypesDto.DateTime, snapshot.CreatedAt);
        entity.SetAttributeValue(AttrSnapshotJson, AttributeValueTypesDto.String,
            JsonSerializer.Serialize(content, JsonOptions));
        await repository.InsertOneRtEntityAsync(session, BackupCkTypeId, entity).ConfigureAwait(false);
        return entity;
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
