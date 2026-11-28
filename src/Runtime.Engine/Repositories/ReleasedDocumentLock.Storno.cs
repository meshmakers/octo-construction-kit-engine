using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.RuleEngine;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

internal static partial class ReleasedDocumentLock
{
    /// <summary>Version-less id of the association role <c>System/Cancels</c> (storno to original, design note 1.6).</summary>
    internal static readonly RtCkId<CkAssociationRoleId> CancelsRoleId = new("System/Cancels");

    /// <summary>
    ///     The storno rules (design note D6, D7 and 1.6) for one batch, before anything of it is written. A storno is a
    ///     document with an outbound <c>System/Cancels</c> association to the original it cancels; the original is not
    ///     written (an inbound association of a released document is allowed by the lock), so it stays unchanged. When
    ///     the batch creates a <c>Cancels</c> association, the original must be a released document (D7, else 169), must
    ///     not be a storno itself (171), and the storno must be of the type its number range configures
    ///     (<c>Release.StornoCkTypeId</c>, else 172). After the batch an original has at most one released storno (D6,
    ///     170): checked when the batch creates a <c>Cancels</c> association or writes a document that has one (the write
    ///     that releases a storno). Reads only when the batch creates a <c>Cancels</c> association or writes a document of
    ///     a numbered type.
    /// </summary>
    /// <returns>
    ///     The stornos the batch releases (not released before, released after the batch), each with its original, for
    ///     the <c>Storno</c> entries of the audit trail.
    /// </returns>
    public static async Task<IReadOnlyList<StornoRelease>> CheckStornosAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService, EntityRuleEngineResult<RtEntity> entities,
        IReadOnlyList<RtAssociation> createdAssociations, IReadOnlyList<RtAssociation> deletedAssociations)
    {
        var created = createdAssociations.Where(IsCancels).ToList();
        var deleted = deletedAssociations.Where(IsCancels).Select(a => a.AssociationId).ToHashSet();
        var scope = new LockScope(session, repositoryDataSource, ckCacheService);

        // A document is its id in a collection: two collections may hold an entity of the same id, and a write or an
        // association reaches the one of the collection of the type it names.
        (string Collection, OctoObjectId RtId) Key(RtCkId<CkTypeId>? ckTypeId, OctoObjectId rtId) =>
            (scope.NumberedCollectionOf(ckTypeId) ?? ckTypeId?.FullName ?? string.Empty, rtId);

        // The documents of numbered types the batch writes, as the write leaves them: a storno may be released here.
        // A write that names a sibling type reaches the stored document all the same: kept when its collection holds a
        // numbered type, and judged below by the stored type.
        var resulting =
            new Dictionary<(string, OctoObjectId), (RtCkId<CkTypeId> CkTypeId, Func<RtEntity?, RtEntity> Of)>();
        void AddResulting(RtCkId<CkTypeId> ckTypeId, OctoObjectId rtId, Func<RtEntity?, RtEntity> of)
        {
            if (scope.IsInNumberedCollection(ckTypeId))
            {
                resulting[Key(ckTypeId, rtId)] = (ckTypeId, of);
            }
        }

        foreach (var (id, partial) in entities.RtEntitiesToUpdate)
        {
            AddResulting(id.CkTypeId, id.RtId, stored => stored == null ? partial
                : NumberRangeReleaseLock.Overlay(stored, partial));
        }

        foreach (var (id, replacement) in entities.RtEntitiesToReplace)
        {
            AddResulting(id.CkTypeId, id.RtId, _ => replacement);
        }

        foreach (var inserted in entities.RtEntitiesToInsert.Where(e => e.RtId != OctoObjectId.Empty))
        {
            AddResulting(inserted.GetRtCkTypeId(), inserted.RtId, _ => inserted);
        }

        if (created.Count == 0 && resulting.Count == 0)
        {
            return [];
        }

        var edges = new List<RtAssociation>(created);
        if (resulting.Count > 0)
        {
            var writtenIds = resulting.Keys.Select(k => k.Item2).Distinct().ToList();
            edges.AddRange((await repositoryDataSource.RtAssociations
                    .FindManyAsync(session, a => writtenIds.Contains(a.OriginRtId)).ConfigureAwait(false))
                .Where(a => IsCancels(a) && !deleted.Contains(a.AssociationId) &&
                            resulting.ContainsKey(Key(a.OriginCkTypeId, a.OriginRtId))));
        }

        if (edges.Count == 0)
        {
            return [];
        }

        var originals = edges
            .Select(e => (Key: Key(e.TargetCkTypeId, e.TargetRtId), Id: new RtEntityId(e.TargetCkTypeId, e.TargetRtId)))
            .DistinctBy(o => o.Key).ToList();
        var originalIds = originals.Select(o => o.Id.RtId).Distinct().ToList();
        var stored = (await repositoryDataSource.RtAssociations
                .FindManyAsync(session, a => originalIds.Contains(a.TargetRtId) || originalIds.Contains(a.OriginRtId))
                .ConfigureAwait(false))
            .Where(a => IsCancels(a) && !deleted.Contains(a.AssociationId)).ToList();
        var allEdges = stored.Concat(created).ToList();

        var documents = allEdges.Select(e => new RtEntityId(e.TargetCkTypeId, e.TargetRtId))
            .Concat(allEdges.Select(e => new RtEntityId(e.OriginCkTypeId, e.OriginRtId))).ToList();
        await scope.LoadAsync(documents).ConfigureAwait(false);

        // The type of a document is its stored type, or the type the batch inserts it as, never the type an association
        // names for it.
        var insertedTypes = entities.RtEntitiesToInsert.Where(e => e.RtId != OctoObjectId.Empty)
            .GroupBy(e => Key(e.GetRtCkTypeId(), e.RtId)).ToDictionary(g => g.Key, g => g.First().GetRtCkTypeId());

        RtCkId<CkTypeId> TypeOf(OctoObjectId rtId, RtCkId<CkTypeId> named) =>
            scope.Stored(new RtEntityId(named, rtId))?.CkTypeId ?? insertedTypes.GetValueOrDefault(Key(named, rtId)) ??
            named;

        await scope.EnsureRangesAsync(documents.Select(d => d.CkTypeId)
                .Concat(documents.Select(d => TypeOf(d.RtId, d.CkTypeId))).DistinctBy(t => t.FullName))
            .ConfigureAwait(false);

        bool IsReleased(OctoObjectId rtId, RtCkId<CkTypeId> ckTypeId)
        {
            var storedDocument = scope.Stored(new RtEntityId(ckTypeId, rtId));
            var type = TypeOf(rtId, ckTypeId);
            if (resulting.TryGetValue(Key(ckTypeId, rtId), out var write))
            {
                return scope.IsReleasedState(write.Of(storedDocument), type);
            }

            return storedDocument != null && scope.IsReleasedState(storedDocument, type);
        }

        var result = new OperationResult();
        bool IsOriginal((string, OctoObjectId) key, RtAssociation e) => Key(e.TargetCkTypeId, e.TargetRtId) == key;

        foreach (var (originalKey, originalEntityId) in originals)
        {
            var originalId = originalEntityId.RtId;
            var originalType = originalEntityId.CkTypeId.FullName;
            foreach (var edge in created.Where(e => IsOriginal(originalKey, e)))
            {
                var stornoCkTypeId = TypeOf(edge.OriginRtId, edge.OriginCkTypeId);
                var stornoType = stornoCkTypeId.FullName;
                if (!scope.TryGetReleased(originalEntityId, out var releasedOriginal))
                {
                    result.AddMessage(MessageCodes.RtStornoOfUnreleasedDocument($"{stornoType}@{edge.OriginRtId}",
                        edge.OriginRtId, stornoType, originalId, originalType));
                }
                else if (allEdges.Any(e => Key(e.OriginCkTypeId, e.OriginRtId) == originalKey))
                {
                    result.AddMessage(MessageCodes.RtStornoOfStorno($"{stornoType}@{edge.OriginRtId}", originalId,
                        originalType, edge.OriginRtId));
                }
                else if (!releasedOriginal.StornoCkTypeIds.Any(t => scope.IsTypeOrDerived(stornoCkTypeId, t)))
                {
                    var configured = releasedOriginal.StornoCkTypeIds.Count == 0
                        ? "none"
                        : string.Join(", ", releasedOriginal.StornoCkTypeIds);
                    result.AddMessage(MessageCodes.RtStornoTypeNotConfigured($"{stornoType}@{edge.OriginRtId}",
                        edge.OriginRtId, stornoType, originalId, originalType, configured));
                }
            }

            // D6: one released storno per original after the batch.
            var releasedStornos = allEdges.Where(e => IsOriginal(originalKey, e))
                .Select(e => (e.OriginRtId, e.OriginCkTypeId, Key: Key(e.OriginCkTypeId, e.OriginRtId)))
                .DistinctBy(s => s.Key)
                .Where(s => IsReleased(s.OriginRtId, s.OriginCkTypeId)).ToList();
            if (releasedStornos.Count > 1)
            {
                // The one released before the batch is the existing storno; the others would be second ones.
                var existing = releasedStornos.FirstOrDefault(s =>
                    !resulting.ContainsKey(s.Key) && created.All(c => Key(c.OriginCkTypeId, c.OriginRtId) != s.Key),
                    releasedStornos[0]);
                foreach (var second in releasedStornos.Where(s => s.Key != existing.Key))
                {
                    result.AddMessage(MessageCodes.RtStornoOriginalAlreadyCancelled($"{originalType}@{originalId}",
                        originalId, originalType, existing.OriginRtId, second.OriginRtId));
                }
            }
        }

        if (result.HasErrors || result.HasFatalErrors)
        {
            throw new StornoRefusedException(result);
        }

        // The stornos this batch releases: written by it, released after it and not released before.
        return allEdges.Where(e => resulting.ContainsKey(Key(e.OriginCkTypeId, e.OriginRtId)))
            .DistinctBy(e => (Key(e.OriginCkTypeId, e.OriginRtId), Key(e.TargetCkTypeId, e.TargetRtId)))
            .Where(e => IsReleased(e.OriginRtId, e.OriginCkTypeId))
            .Where(e =>
            {
                var storedStorno = scope.Stored(new RtEntityId(e.OriginCkTypeId, e.OriginRtId));
                return storedStorno == null ||
                       !scope.IsReleasedState(storedStorno, storedStorno.CkTypeId ?? e.OriginCkTypeId);
            })
            .Select(e => new StornoRelease(new RtEntityId(e.OriginCkTypeId, e.OriginRtId),
                new RtEntityId(e.TargetCkTypeId, e.TargetRtId)))
            .ToList();
    }

    /// <summary>
    ///     The storno releases of <paramref name="releases" /> whose storno no skipped update of <paramref name="skipped" />
    ///     wrote (a guard or a missing record-array item skipped it, so the storno stays a draft). A skipped update and a
    ///     storno are the same document only with the same id in the same collection: a skipped write of an entity of
    ///     another collection with the storno's id does not drop its entries.
    /// </summary>
    public static IReadOnlyList<StornoRelease> WithoutSkipped(IOctoSession session,
        IRepositoryDataSource repositoryDataSource, ICkCacheService ckCacheService,
        IReadOnlyList<StornoRelease> releases, IReadOnlyCollection<RtEntityId> skipped)
    {
        if (releases.Count == 0 || skipped.Count == 0)
        {
            return releases;
        }

        var scope = new LockScope(session, repositoryDataSource, ckCacheService);
        return releases.Where(r => !skipped.Any(s => scope.SameDocument(s, r.Storno))).ToList();
    }

    /// <summary>A storno a batch releases and the original it cancels.</summary>
    internal sealed record StornoRelease(RtEntityId Storno, RtEntityId Original);

    private static bool IsCancels(RtAssociation association) =>
        string.Equals(association.AssociationRoleId?.FullName, CancelsRoleId.FullName, StringComparison.Ordinal);
}
