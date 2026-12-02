using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>
///     a blueprint (seed data on install, the diff of a blueprint update) must not drop an identity-owned
///     association edge (<see cref="IdentityOwnedWrites.AssociationRoleIds" />: role assignment, group membership and
///     nesting, impersonation, data-permission role grants) because its target does not exist. The import drops such an
///     edge as dangling, and unlike other edges it is never deferred (identity edges are written only by
///     the identity service or a seed), so the apply used to succeed with a client or group that silently lacks its role.
///     The preflight runs before the import, so a refusal writes nothing: the apply fails with message 175 naming every
///     missing target. An edge whose target is an entity of the same seed or already stored in the tenant passes.
/// </summary>
internal static class BlueprintIdentityEdgeGuard
{
    /// <summary>The message number of the refusal (<c>BlueprintSeedIdentityEdgeTargetMissing</c>).</summary>
    internal const int MessageNumber = 175;

    /// <summary>
    ///     Returns one error message per identity-owned association edge of <paramref name="entities" /> whose target is
    ///     neither one of <paramref name="entities" /> nor stored in the tenant. Empty when every target exists. Reads only
    ///     the targets that are not part of the seed, one query per target type.
    /// </summary>
    internal static async Task<IReadOnlyList<OperationMessage>> FindMissingTargetsAsync(IRuntimeRepository repository,
        IEnumerable<RtEntityTcDto> entities)
    {
        var entityList = entities as IReadOnlyCollection<RtEntityTcDto> ?? entities.ToList();
        var edges = entityList
            .SelectMany(e => (e.Associations ?? []).Select(a => (Origin: e, Association: a)))
            .Where(x => IdentityOwnedWrites.IsIdentityOwnedAssociation(x.Association.RoleId))
            .ToList();
        if (edges.Count == 0)
        {
            return [];
        }

        var inSeed = entityList.Select(e => e.RtId).ToHashSet();
        var outside = edges.Where(x => !inSeed.Contains(x.Association.TargetRtId)).ToList();
        if (outside.Count == 0)
        {
            return [];
        }

        var stored = new HashSet<OctoObjectId>();
        IOctoSession? session = null;
        try
        {
            foreach (var byType in outside.Where(x => x.Association.TargetCkTypeId != null)
                         .GroupBy(x => x.Association.TargetCkTypeId))
            {
                var rtIds = byType.Select(x => x.Association.TargetRtId).Distinct().ToList();
                session ??= await repository.GetSessionAsync().ConfigureAwait(false);
                var result = await repository.GetRtEntitiesByIdAsync(session, byType.Key, rtIds,
                    RtEntityQueryOptions.Create(), take: rtIds.Count).ConfigureAwait(false);
                stored.UnionWith(result.Items.Select(e => e.RtId));
            }
        }
        finally
        {
            session?.Dispose();
        }

        return outside
            .Where(x => !stored.Contains(x.Association.TargetRtId))
            .Select(x => MessageCodes.BlueprintSeedIdentityEdgeTargetMissing(
                $"{x.Origin.CkTypeId?.SemanticVersionedFullName}@{x.Origin.RtId}",
                x.Association.RoleId.SemanticVersionedFullName,
                $"{x.Origin.CkTypeId?.SemanticVersionedFullName}@{x.Origin.RtId}",
                $"{x.Association.TargetCkTypeId?.SemanticVersionedFullName}@{x.Association.TargetRtId}"))
            .ToList();
    }

    /// <summary>The refusal as a single error string for the string-based result channels.</summary>
    internal static string ToErrorString(OperationMessage message) =>
        $"OCTO-CK{message.MessageNumber}: {message.MessageText}";
}
