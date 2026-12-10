using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     Which end of an association record is its parent when the records of several entities are paged per entity.
/// </summary>
public enum RtAssociationParentKey
{
    /// <summary>The target of the record (the inbound records of an entity).</summary>
    Target,

    /// <summary>The origin of the record (the outbound records of an entity).</summary>
    Origin
}

/// <summary>
///     The association records of one parent for one direction: the total of the matching records and the first of them.
/// </summary>
/// <param name="TotalCount">The number of matching records of the parent</param>
/// <param name="Items">The first matching records of the parent, in the order of the store</param>
public sealed record RtAssociationParentPage(long TotalCount, IReadOnlyList<RtAssociation> Items);
