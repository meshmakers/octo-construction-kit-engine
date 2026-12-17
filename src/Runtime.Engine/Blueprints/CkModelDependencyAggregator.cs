using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.BlueprintCatalogs.DataTransferObjects;

namespace Meshmakers.Octo.Runtime.Engine.Blueprints;

/// <summary>
///     Merges the CK model dependencies (<c>ckModelDependencies</c>) of all blueprints of one apply into one range per
///     model: the intersection of every declared range, i.e. the highest floor and the lowest ceiling (AB#11123).
/// </summary>
/// <remarks>
///     The result does not depend on the order of the blueprints. Before AB#11123 the first declaration in the install
///     order won, so a dependency with a lower floor (EnergyCommunity.Base, <c>Basic.Energy-[2.0,3.0)</c>) hid the
///     higher floor of the root (EnergyCommunity.EdaIntegration, <c>Basic.Energy-[2.2,3.0)</c>) and the installed model
///     was never lifted. Ranges of one model that do not overlap are a conflict: no version satisfies every blueprint.
/// </remarks>
internal static class CkModelDependencyAggregator
{
    /// <summary>Aggregates the CK model dependencies of <paramref name="blueprints" />.</summary>
    /// <param name="blueprints">The blueprints of the apply, in install order.</param>
    /// <returns>
    ///     One dependency per model name, in the order the names first appear, and one text per model whose declared
    ///     ranges do not overlap (empty when there is none).
    /// </returns>
    internal static CkModelDependencyAggregation Aggregate(IEnumerable<BlueprintMetaRootDto> blueprints)
    {
        var declarations = blueprints
            .SelectMany(bp => (bp.CkModelDependencies ?? []).Select(d => (Blueprint: bp.BlueprintId, Dependency: d)))
            .GroupBy(x => x.Dependency.Name, StringComparer.Ordinal);

        var dependencies = new List<CkModelIdVersionRange>();
        var conflicts = new List<string>();
        foreach (var group in declarations)
        {
            var ranges = group.Select(x => x.Dependency).ToList();
            var bounds = ranges.Aggregate(Bounds.Unbounded, (acc, d) => acc.Intersect(d.ModelVersionRange));
            if (bounds.IsEmpty)
            {
                var declared = string.Join(", ",
                    group.Select(x => $"{x.Dependency.ModelVersionRange} ({x.Blueprint.FullName})"));
                conflicts.Add($"CK model '{group.Key}' is declared with ranges that do not overlap: {declared}. " +
                              "No version satisfies every blueprint of this install.");
                continue;
            }

            // Keep a declared range when it already is the intersection (its text stays as the author wrote it),
            // otherwise build the combined range (floor of one declaration, ceiling of another).
            var exact = ranges.FirstOrDefault(d => bounds.Matches(d.ModelVersionRange));
            dependencies.Add(exact ?? new CkModelIdVersionRange(group.Key, bounds.ToRangeString()));
        }

        return new CkModelDependencyAggregation(dependencies, conflicts);
    }

    private readonly record struct Bounds(CkVersion? Min, bool MinInclusive, CkVersion? Max, bool MaxInclusive)
    {
        internal static Bounds Unbounded => new(null, false, null, false);

        internal bool IsEmpty
        {
            get
            {
                if (Min == null || Max == null)
                {
                    return false;
                }

                var cmp = Min.Value.CompareTo(Max.Value);
                return cmp > 0 || (cmp == 0 && !(MinInclusive && MaxInclusive));
            }
        }

        internal Bounds Intersect(CkVersionRange range)
        {
            var (min, minInclusive) = (Min, MinInclusive);
            if (range.MinVersion is { } otherMin)
            {
                var cmp = min == null ? -1 : min.Value.CompareTo(otherMin);
                if (cmp < 0)
                {
                    (min, minInclusive) = (otherMin, range.MinInclusive);
                }
                else if (cmp == 0)
                {
                    minInclusive = minInclusive && range.MinInclusive;
                }
            }

            var (max, maxInclusive) = (Max, MaxInclusive);
            if (range.MaxVersion is { } otherMax)
            {
                var cmp = max == null ? 1 : max.Value.CompareTo(otherMax);
                if (cmp > 0)
                {
                    (max, maxInclusive) = (otherMax, range.MaxInclusive);
                }
                else if (cmp == 0)
                {
                    maxInclusive = maxInclusive && range.MaxInclusive;
                }
            }

            return new Bounds(min, minInclusive, max, maxInclusive);
        }

        internal bool Matches(CkVersionRange range) =>
            Nullable.Equals(Min, range.MinVersion) && (Min == null || MinInclusive == range.MinInclusive) &&
            Nullable.Equals(Max, range.MaxVersion) && (Max == null || MaxInclusive == range.MaxInclusive);

        internal string ToRangeString()
        {
            if (Min != null && Max != null && Min.Value.Equals(Max.Value))
            {
                return $"[{Min}]";
            }

            return $"{(Min != null && MinInclusive ? "[" : "(")}{Min},{Max}{(Max != null && MaxInclusive ? "]" : ")")}";
        }
    }
}

/// <summary>Result of <see cref="CkModelDependencyAggregator.Aggregate" />.</summary>
/// <param name="Dependencies">One dependency per CK model name with the intersected range.</param>
/// <param name="Conflicts">One text per CK model whose declared ranges do not overlap.</param>
internal sealed record CkModelDependencyAggregation(
    IReadOnlyList<CkModelIdVersionRange> Dependencies,
    IReadOnlyList<string> Conflicts);
