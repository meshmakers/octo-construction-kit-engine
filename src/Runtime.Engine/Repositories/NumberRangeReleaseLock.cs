using System.Collections;
using System.Globalization;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Engine.Messages;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Runtime.Engine.Repositories;

/// <summary>
///     Decision D11 of the design note <c>docs/concept-number-ranges-and-released-documents.md</c>: once a number range
///     with a release configuration has handed out its first number, a write to the range must not unlock its documents.
///     A write to such a <c>System/AutoIncrement</c> entity is refused (message 168) when it removes <c>Release</c> (or
///     leaves it unreadable), changes <c>StateAttribute</c> or <c>StornoCkTypeId</c>, removes a value from
///     <c>ReleasedValues</c> or adds one to <c>ChangeableAttributes</c>, and the range itself is never deleted. Adding a
///     released value and removing a changeable attribute lock more and are allowed; before the first number everything
///     stays configurable. Called from the same places as <see cref="ReleasedDocumentLock" /> (every write of
///     <see cref="BulkRtMutation" /> and the bulk import), so no option and no identity skips it.
/// </summary>
internal static class NumberRangeReleaseLock
{
    internal const string CurrentValueAttribute = "CurrentValue";
    internal const string StartValueAttribute = "StartValue";
    internal const string PeriodsAttribute = "Periods";
    internal const string FiscalYearAttribute = "FiscalYear";

    /// <summary>Pseudo attribute name of a write that renames or clears the range's <c>RtWellKnownName</c>.</summary>
    internal const string RtWellKnownNameChange = "rtWellKnownName";

    /// <summary>State shown in the refusal of a range write.</summary>
    internal const string NumberedState = "numbered";

    /// <summary>One write to a range: the target, the operation and the range as the write leaves it (null: deleted).</summary>
    internal sealed record RangeWrite(RtEntityId Target, string Operation, Func<RtEntity, RtEntity?> Resulting);

    /// <summary>
    ///     Refuses the writes of <paramref name="writes" /> that change the release configuration of a numbered range.
    ///     Reads only when a write targets a <c>System/AutoIncrement</c> entity.
    /// </summary>
    public static async Task CheckAsync(IOctoSession session, IRepositoryDataSource repositoryDataSource,
        ICkCacheService ckCacheService, IReadOnlyList<RangeWrite> writes)
    {
        // A new range without an id is judged like one with an id: it is stored all the same.
        var rangeWrites = writes.Where(w => IsRange(w.Target.CkTypeId)).ToList();
        if (rangeWrites.Count == 0 ||
            !ckCacheService.TryGetRtCkType(repositoryDataSource.TenantId, ReleasedDocumentLock.AutoIncrementCkTypeId,
                out var rangeGraph))
        {
            return;
        }

        var ids = rangeWrites.Select(w => w.Target.RtId).Where(id => id != OctoObjectId.Empty).Distinct().ToList();
        var collection = repositoryDataSource.GetRtCollection<RtEntity>(rangeGraph);
        var stored = ids.Count == 0
            ? new Dictionary<OctoObjectId, RtEntity>()
            : (await collection.FindManyAsync(session, e => ids.Contains(e.RtId)).ConfigureAwait(false))
            .ToDictionary(e => e.RtId);

        // The range every write leaves (null: deleted, or an update of a range that is not stored and writes nothing).
        var resultingRanges = new Dictionary<RangeWrite, RtEntity?>(ReferenceEqualityComparer.Instance);
        foreach (var write in rangeWrites)
        {
            resultingRanges[write] = write.Target.RtId != OctoObjectId.Empty &&
                                     stored.TryGetValue(write.Target.RtId, out var storedRange)
                ? write.Resulting(storedRange)
                : write.Operation is ReleasedDocumentLock.OperationUpdate or ReleasedDocumentLock.OperationDelete
                    ? null
                    : write.Resulting(new RtEntity(write.Target.CkTypeId, write.Target.RtId));
        }

        // The lock and the number modifier find a range by its name: a range with Release never shares its name with
        // another range, stored or written by the same batch, so its documents are never numbered from another counter.
        var names = resultingRanges.Values.Select(r => r?.RtWellKnownName).OfType<string>()
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.Ordinal).ToList();
        var namedRanges = names.Count == 0
            ? []
            : await collection.FindManyAsync(session, e => names.Contains(e.RtWellKnownName!)).ConfigureAwait(false);
        var rangesAfter = RangesAfterTheBatch(namedRanges, rangeWrites, resultingRanges);

        var result = new OperationResult();
        var refusals = new List<ReleasedDocumentRefusal>();
        foreach (var write in rangeWrites)
        {
            var resulting = resultingRanges[write];
            var resultingName = resulting?.RtWellKnownName;
            var takesAName = resulting != null && SharesANameWithRelease(write, resulting, rangesAfter);
            if (write.Target.RtId == OctoObjectId.Empty || !stored.TryGetValue(write.Target.RtId, out var range))
            {
                // A new range is judged by itself: it must not share a name with a range with Release, and with Release
                // it must not carry a fiscal year twice or as text (no later write could repair its periods).
                if (!takesAName && !HasInvalidReleasePeriods(resulting))
                {
                    continue;
                }

                range = resulting!;
            }

            var changes = ForbiddenChanges(range, resulting);
            if (takesAName && !changes.Contains(RtWellKnownNameChange, StringComparer.Ordinal))
            {
                changes.Add(RtWellKnownNameChange);
            }

            if (changes.Count == 0)
            {
                continue;
            }

            var id = new RtEntityId(range.CkTypeId ?? write.Target.CkTypeId, range.RtId);
            var name = (takesAName ? resultingName : range.RtWellKnownName) ?? range.RtId.ToString();
            refusals.Add(new ReleasedDocumentRefusal(id, write.Operation, changes, NumberedState, name));
            NumberRangeRelease.TryCreate(range, out var release, out _);
            result.AddMessage(MessageCodes.RtReleasedDocumentLocked($"{id.CkTypeId.FullName}@{id.RtId}", id.RtId,
                id.CkTypeId.FullName, NumberedState, name, write.Operation, string.Join(", ", changes),
                string.Join(", ", (release?.ChangeableAttributes ?? []).Order(StringComparer.Ordinal))));
        }

        if (refusals.Count > 0)
        {
            throw new ReleasedDocumentLockedException(result, refusals);
        }
    }

    /// <summary>One range as the batch leaves it: its write (null: stored and not written by the batch) and its id.</summary>
    private sealed record RangeAfter(RangeWrite? Write, OctoObjectId RtId, RtEntity Range);

    /// <summary>
    ///     The ranges of the names the batch writes as the batch leaves them: the stored ranges it does not write, and
    ///     every range it writes (new ones without an id included), as written.
    /// </summary>
    private static List<RangeAfter> RangesAfterTheBatch(IEnumerable<RtEntity> namedRanges,
        IReadOnlyList<RangeWrite> rangeWrites, IReadOnlyDictionary<RangeWrite, RtEntity?> resultingRanges)
    {
        var writtenIds = rangeWrites.Select(w => w.Target.RtId).Where(id => id != OctoObjectId.Empty).ToHashSet();
        var after = namedRanges.Where(r => !writtenIds.Contains(r.RtId))
            .Select(r => new RangeAfter(null, r.RtId, r)).ToList();
        after.AddRange(rangeWrites.Where(w => resultingRanges[w] != null)
            .Select(w => new RangeAfter(w, w.Target.RtId, resultingRanges[w]!)));
        return after;
    }

    /// <summary>
    ///     True when <paramref name="resulting" />, the range <paramref name="write" /> leaves, shares its name with
    ///     another range after the batch and one of the two has a release configuration.
    /// </summary>
    private static bool SharesANameWithRelease(RangeWrite write, RtEntity resulting, IEnumerable<RangeAfter> rangesAfter)
    {
        var name = resulting.RtWellKnownName;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var others = rangesAfter.Where(a => !ReferenceEquals(a.Write, write) &&
                                            (a.RtId == OctoObjectId.Empty || a.RtId != write.Target.RtId) &&
                                            string.Equals(a.Range.RtWellKnownName, name, StringComparison.Ordinal))
            .ToList();
        return others.Count > 0 && (HasRelease(resulting) || others.Any(o => HasRelease(o.Range)));
    }

    private static bool HasRelease(RtEntity range) =>
        range.GetAttributeValueOrDefault(NumberRangeRelease.ReleaseAttribute) != null;

    /// <summary>
    ///     Whether <paramref name="range" /> has a release configuration and a fiscal year twice or as a non-integer value
    ///     in its periods.
    /// </summary>
    private static bool HasInvalidReleasePeriods(RtEntity? range) =>
        range?.GetAttributeValueOrDefault(NumberRangeRelease.ReleaseAttribute) != null && HasInvalidPeriodYears(range);

    /// <summary>
    ///     The changes of the release configuration from <paramref name="stored" /> to <paramref name="resulting" /> that
    ///     D11 refuses; empty when the stored range has no release configuration or has not numbered yet. A numbered
    ///     range whose stored configuration cannot be read keeps its name, its counters and a <c>Release</c>.
    ///     <paramref name="resulting" /> null is a delete.
    /// </summary>
    public static List<string> ForbiddenChanges(RtEntity stored, RtEntity? resulting)
    {
        var changes = new List<string>();

        // A range with Release keeps one integer fiscal year per period: the allocator raises every entry of a year and
        // reads the first, and matches the year as a number, so a second entry or a text year would hand out a number
        // again.
        if (HasInvalidReleasePeriods(resulting))
        {
            changes.Add(PeriodsAttribute);
        }

        if (stored.GetAttributeValueOrDefault(NumberRangeRelease.ReleaseAttribute) == null || !HasNumbered(stored))
        {
            return changes;
        }

        // A stored configuration that cannot be read locks the documents of the range (fail closed); the range keeps
        // that lock: it is not deleted or renamed and keeps a Release. Writing a readable configuration repairs it.
        var readable = NumberRangeRelease.TryCreate(stored, out var before, out _) && before != null;

        if (resulting == null)
        {
            changes.Add(ReleasedDocumentLock.RtStateChange);
            return changes;
        }

        // The lock and the number modifier find the range by its name: renaming or clearing it unlocks its documents.
        if (!string.Equals(stored.RtWellKnownName, resulting.RtWellKnownName, StringComparison.Ordinal))
        {
            changes.Add(RtWellKnownNameChange);
        }

        // A numbered range's counter only moves up: a lower counter, a lower or removed period, or a start value
        // raised above the next number would hand out issued numbers again (or unlock its documents once the range
        // counts as not numbered). The allocator only raises a counter and writes it outside this funnel.
        foreach (var change in CounterMovesBack(stored, resulting))
        {
            AddOnce(changes, change);
        }

        if (!HasNumbered(resulting))
        {
            foreach (var change in CounterChanges(stored, resulting))
            {
                AddOnce(changes, change);
            }
        }

        if (!readable)
        {
            if (resulting.GetAttributeValueOrDefault(NumberRangeRelease.ReleaseAttribute) == null)
            {
                changes.Add(NumberRangeRelease.ReleaseAttribute);
            }

            return changes;
        }

        if (!NumberRangeRelease.TryCreate(resulting, out var after, out _) || after == null)
        {
            changes.Add(NumberRangeRelease.ReleaseAttribute);
            return changes;
        }

        if (!string.Equals(before!.StateAttribute, after.StateAttribute, StringComparison.Ordinal))
        {
            changes.Add(Member(NumberRangeRelease.StateAttributeAttribute));
        }

        if (!string.Equals(StornoCkTypeIdOf(stored), StornoCkTypeIdOf(resulting), StringComparison.Ordinal))
        {
            changes.Add(Member(NumberRangeRelease.StornoCkTypeIdAttribute));
        }

        if (before.ReleasedValues.Except(after.ReleasedValues, StringComparer.Ordinal).Any())
        {
            changes.Add(Member(NumberRangeRelease.ReleasedValuesAttribute));
        }

        if (AddsChangeableAttributes(before, after))
        {
            changes.Add(Member(NumberRangeRelease.ChangeableAttributesAttribute));
        }

        return changes;
    }

    /// <summary>
    ///     The counter attributes a write moves back: <c>CurrentValue</c> lowered, a period's counter lowered or the
    ///     period removed, <c>StartValue</c> raised above the next number of the range.
    /// </summary>
    private static List<string> CounterMovesBack(RtEntity stored, RtEntity resulting)
    {
        var changes = new List<string>();
        var storedCurrent = ToLong(stored.GetAttributeValueOrDefault(CurrentValueAttribute)) ?? 0;
        if ((ToLong(resulting.GetAttributeValueOrDefault(CurrentValueAttribute)) ?? 0) < storedCurrent)
        {
            changes.Add(CurrentValueAttribute);
        }

        var storedPeriods = PeriodValues(stored);
        var resultingPeriods = PeriodValues(resulting);
        if (storedPeriods.Any(p => !resultingPeriods.TryGetValue(p.Key, out var value) || value < p.Value))
        {
            changes.Add(PeriodsAttribute);
        }

        var storedStart = ToLong(stored.GetAttributeValueOrDefault(StartValueAttribute));
        var resultingStart = ToLong(resulting.GetAttributeValueOrDefault(StartValueAttribute));
        var highest = Math.Max(storedCurrent, storedPeriods.Count > 0 ? storedPeriods.Values.Max() : 0);
        var nextNumber = Math.Max(highest, (storedStart ?? 1) - 1) + 1;
        if (resultingStart is { } start && start != storedStart && start > nextNumber)
        {
            changes.Add(StartValueAttribute);
        }

        return changes;
    }

    /// <summary>
    ///     The counter of every period of the range, by its integer fiscal year; of two entries of one year the first
    ///     counts, as for the allocator. A period without an integer year is left out (refused in a write, see
    ///     <see cref="HasInvalidPeriodYears" />).
    /// </summary>
    private static Dictionary<long, long> PeriodValues(RtEntity range)
    {
        var values = new Dictionary<long, long>();
        foreach (var period in PeriodsOf(range))
        {
            if (period is RtTypeWithAttributes record &&
                IntegerYear(record.GetAttributeValueOrDefault(FiscalYearAttribute)) is { } year)
            {
                values.TryAdd(year, ToLong(record.GetAttributeValueOrDefault(CurrentValueAttribute)) ?? 0);
            }
        }

        return values;
    }

    /// <summary>True when a period of the range has no integer fiscal year, or a fiscal year appears twice.</summary>
    private static bool HasInvalidPeriodYears(RtEntity range)
    {
        var years = new HashSet<long>();
        foreach (var period in PeriodsOf(range))
        {
            if (period is not RtTypeWithAttributes record ||
                IntegerYear(record.GetAttributeValueOrDefault(FiscalYearAttribute)) is not { } year ||
                !years.Add(year))
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<object?> PeriodsOf(RtEntity range) =>
        range.GetAttributeValueOrDefault(PeriodsAttribute) is IEnumerable periods and not string
            ? periods.Cast<object?>()
            : [];

    /// <summary>The fiscal year when it is stored as an integer (a text such as "2025" does not match the allocator).</summary>
    private static long? IntegerYear(object? value) => value switch
    {
        int i => i,
        long l => l,
        short s => s,
        byte b => b,
        uint u => u,
        ushort us => us,
        sbyte sb => sb,
        _ => null
    };

    private static void AddOnce(List<string> changes, string change)
    {
        if (!changes.Contains(change, StringComparer.Ordinal))
        {
            changes.Add(change);
        }
    }

    /// <summary>The counter attributes whose written value leaves the range without a handed-out number.</summary>
    private static List<string> CounterChanges(RtEntity stored, RtEntity resulting)
    {
        var changes = new List<string>();
        foreach (var name in new[] { CurrentValueAttribute, StartValueAttribute })
        {
            if (ToLong(stored.GetAttributeValueOrDefault(name)) != ToLong(resulting.GetAttributeValueOrDefault(name)))
            {
                changes.Add(name);
            }
        }

        if (MaxPeriodValue(stored) != MaxPeriodValue(resulting))
        {
            changes.Add(PeriodsAttribute);
        }

        if (changes.Count == 0)
        {
            changes.Add(CurrentValueAttribute);
        }

        return changes;
    }

    private static long? MaxPeriodValue(RtEntity range)
    {
        long? max = null;
        if (range.GetAttributeValueOrDefault(PeriodsAttribute) is IEnumerable periods and not string)
        {
            foreach (var period in periods)
            {
                if (period is RtTypeWithAttributes record &&
                    ToLong(record.GetAttributeValueOrDefault(CurrentValueAttribute)) is { } value &&
                    (max == null || value > max))
                {
                    max = value;
                }
            }
        }

        return max;
    }

    /// <summary>
    ///     The strict rule on <c>ChangeableAttributes</c> (decided by the developer): after the first number no attribute
    ///     may become changeable. Kept on its own so that it can be dropped without touching the other rules.
    /// </summary>
    private static bool AddsChangeableAttributes(NumberRangeRelease before, NumberRangeRelease after) =>
        after.ChangeableAttributes.Except(before.ChangeableAttributes, StringComparer.Ordinal).Any();

    /// <summary>
    ///     True when the range has handed out a number: a period whose counter reached the first number of a period
    ///     (<c>StartValue</c>, or 1), or a counter that reached <c>StartValue</c> - without a start value any counter above
    ///     0, which also counts a counter configured above 0 as numbered (fail closed).
    /// </summary>
    public static bool HasNumbered(RtEntity range)
    {
        var startValue = ToLong(range.GetAttributeValueOrDefault(StartValueAttribute));
        if (range.GetAttributeValueOrDefault(PeriodsAttribute) is IEnumerable periods and not string)
        {
            foreach (var period in periods)
            {
                if (period is RtTypeWithAttributes record &&
                    ToLong(record.GetAttributeValueOrDefault(CurrentValueAttribute)) is { } periodValue &&
                    periodValue >= (startValue ?? 1))
                {
                    return true;
                }
            }
        }

        var currentValue = ToLong(range.GetAttributeValueOrDefault(CurrentValueAttribute)) ?? 0;
        return startValue is { } start ? currentValue >= start : currentValue > 0;
    }

    /// <summary>
    ///     The range as a partial update leaves it: the stored attributes with the written ones laid over them, and the
    ///     record-array item updates of the same write applied to the stored items they match. A member path into
    ///     <c>Release</c> cannot be laid over; it leaves the configuration unreadable, so it is refused on a numbered
    ///     range.
    /// </summary>
    public static RtEntity Overlay(RtEntity stored, RtEntity partial,
        IReadOnlyList<RtRecordArrayItemUpdate>? itemUpdates = null)
    {
        var resulting = new RtEntity(stored.GetRtCkTypeId(), stored.RtId, stored.Attributes)
        {
            // A partial update writes the name only when it carries one (MongoDataSourceMapper.ApplyUpdate).
            RtWellKnownName = string.IsNullOrWhiteSpace(partial.RtWellKnownName)
                ? stored.RtWellKnownName
                : partial.RtWellKnownName
        };
        foreach (var (name, value) in partial.Attributes)
        {
            if (name.StartsWith(NumberRangeRelease.ReleaseAttribute + ".", StringComparison.Ordinal))
            {
                resulting.SetAttributeRawValue(NumberRangeRelease.ReleaseAttribute, "member path write");
                continue;
            }

            resulting.SetAttributeRawValue(name, value);
        }

        foreach (var itemUpdate in itemUpdates ?? [])
        {
            if (string.Equals(itemUpdate.AttributeName, NumberRangeRelease.ReleaseAttribute, StringComparison.Ordinal))
            {
                resulting.SetAttributeRawValue(NumberRangeRelease.ReleaseAttribute, "item update");
                continue;
            }

            resulting.SetAttributeRawValue(itemUpdate.AttributeName,
                ApplyItemUpdate(resulting.GetAttributeValueOrDefault(itemUpdate.AttributeName), itemUpdate));
        }

        return resulting;
    }

    /// <summary>
    ///     The items of a record array after <paramref name="itemUpdate" />: every item whose match member equals the
    ///     match value (numbers by value, as MongoDB's array filter matches them) gets the member updates, on a copy.
    /// </summary>
    private static object? ApplyItemUpdate(object? items, RtRecordArrayItemUpdate itemUpdate)
    {
        if (items is not IEnumerable list || items is string)
        {
            return items;
        }

        var updated = new List<object?>();
        foreach (var item in list)
        {
            if (item is RtTypeWithAttributes record &&
                MatchesItem(record.GetAttributeValueOrDefault(itemUpdate.MatchMember), itemUpdate.MatchValue))
            {
                var copy = new RtRecord((record as RtRecord)?.CkRecordId!, record.Attributes);
                foreach (var (member, value) in itemUpdate.MemberUpdates)
                {
                    copy.SetAttributeRawValue(member, value);
                }

                updated.Add(copy);
                continue;
            }

            updated.Add(item);
        }

        return updated;
    }

    private static bool MatchesItem(object? stored, object matchValue)
    {
        if (stored == null)
        {
            return false;
        }

        if (IsNumber(stored) && IsNumber(matchValue))
        {
            try
            {
                return LegacyNumeric.ToDecimal(stored, CultureInfo.InvariantCulture) ==
                       LegacyNumeric.ToDecimal(matchValue, CultureInfo.InvariantCulture);
            }
            catch (OverflowException)
            {
                return Convert.ToDouble(stored, CultureInfo.InvariantCulture)
                    .Equals(Convert.ToDouble(matchValue, CultureInfo.InvariantCulture));
            }
        }

        return stored.Equals(matchValue);
    }

    private static bool IsNumber(object value) => value is byte or sbyte or short or ushort or int or uint or long
        or ulong or float or double or decimal;

    private static bool IsRange(RtCkId<CkTypeId>? ckTypeId) =>
        ckTypeId != null && string.Equals(ckTypeId.FullName, ReleasedDocumentLock.AutoIncrementCkTypeId.FullName,
            StringComparison.Ordinal);

    private static string Member(string name) => $"{NumberRangeRelease.ReleaseAttribute}.{name}";

    private static string? StornoCkTypeIdOf(RtEntity range) =>
        (range.GetAttributeValueOrDefault(NumberRangeRelease.ReleaseAttribute) as RtTypeWithAttributes)
        ?.GetAttributeValueOrDefault(NumberRangeRelease.StornoCkTypeIdAttribute) as string;

    private static long? ToLong(object? value)
    {
        try
        {
            return value == null ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }
}
