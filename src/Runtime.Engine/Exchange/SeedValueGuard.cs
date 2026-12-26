using System.Collections;
using System.Text.Json;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;

namespace Meshmakers.Octo.Runtime.Engine.Exchange;

/// <summary>
/// What an Upsert import does with one attribute value (AB#6313).
/// </summary>
public enum SeedValueDecisionKind
{
    /// <summary>The seed value is written (blueprint-owned change, new value, or an allowed blanking).</summary>
    TakeSeed = 0,

    /// <summary>The tenant's existing value is carried over; the seed value does not land.</summary>
    KeepExisting = 1,
}

/// <summary>
/// The decision for one attribute: what to write and whether the seed blanks an existing value.
/// <see cref="Blanking"/> is independent of <see cref="Kind"/>: under
/// <see cref="RtImportBlankingPolicy.Keep"/> it is reported together with <c>KeepExisting</c>, under
/// <see cref="RtImportBlankingPolicy.Allow"/> together with <c>TakeSeed</c>. The preview of AB#6315
/// lists every verdict whose <see cref="Blanking"/> is not <c>None</c>.
/// </summary>
/// <param name="Kind">Keep the existing value or take the seed value.</param>
/// <param name="Blanking">Why the seed counts as blanking, or <c>None</c>.</param>
public readonly record struct SeedValueVerdict(SeedValueDecisionKind Kind, RtImportBlankingReason Blanking)
{
    /// <summary>
    /// For <see cref="RtImportBlankingReason.SeedEmptiesJsonField"/>: the JSON path of the first field the seed
    /// empties (e.g. <c>$.valueAttribute</c>, AB#8263); <c>null</c> otherwise. A field name from the seed, never a value.
    /// </summary>
    public string? JsonPath { get; init; }

    /// <summary>True when the seed would blank a non-empty existing value.</summary>
    public bool IsBlanking => Blanking != RtImportBlankingReason.None;
}

/// <summary>
/// The single, pure rule that decides what happens to an attribute when a seed entity is imported
/// over an existing entity (AB#6313). No repository, cache or logging dependency, so the import
/// pass, the blueprint update preview and tests share exactly one decision.
/// </summary>
/// <remarks>
/// <para>Rule table (first matching row wins):</para>
/// <list type="table">
/// <listheader><term>Situation</term><description>Verdict</description></listheader>
/// <item><term>Existing entity has no value for the attribute</term><description>TakeSeed (new attribute, initial value)</description></item>
/// <item><term>Ownership is TenantOwned, RuntimeState or Secret</term><description>KeepExisting, not blanking (unchanged behaviour of the preserve pass)</description></item>
/// <item><term>SeedOwned, existing value is empty</term><description>TakeSeed (nothing to lose)</description></item>
/// <item><term>SeedOwned, existing non-empty, seed non-empty</term><description>TakeSeed (blueprint-owned change wins, also when the value differs)</description></item>
/// <item><term>SeedOwned, existing and seed are JSON texts and the seed carries an empty string where the existing has a non-empty one</term><description>Blanking with reason SeedEmptiesJsonField and the path of the first emptied field (seed empty skeleton, see below; AB#8263)</description></item>
/// <item><term>SeedOwned, existing non-empty, seed omits the attribute, attribute has a CK default, existing equals the default</term><description>TakeSeed, no finding (the default is materialised again, nothing changes; AB#6395)</description></item>
/// <item><term>SeedOwned, existing non-empty, seed omits the attribute, attribute has a CK default, existing differs from it</term><description>ResetToDefault: KeepExisting under Keep, TakeSeed under Allow (AB#6395)</description></item>
/// <item><term>SeedOwned, existing non-empty, seed empty or omitted</term><description>Blanking: KeepExisting under Keep, TakeSeed under Allow</description></item>
/// </list>
/// <para>
/// "Empty" (<see cref="IsEmpty"/>) is deliberately narrow: <c>null</c>, the empty string, an array
/// without elements, and a record whose members are all empty. Numbers, booleans, enums, dates,
/// time spans and geospatial points are never empty: an explicit <c>0</c>, <c>false</c> or the
/// enum's first member is a value a seed author chose, not blanking. They are only guarded when
/// the seed omits the attribute altogether. Blanking is judged per top-level attribute; a record is
/// replaced or kept as one unit.
/// </para>
/// <para>
/// JSON text attributes (AB#6310): a string attribute can carry a serialized configuration, and a
/// seed then delivers an "empty skeleton" - valid JSON whose string leaves are empty (the EDA adapter
/// configuration: host, user and password <c>""</c>). Such a seed is not an empty string yet it blanks
/// the tenant's credentials. When both the existing and the seed value parse as JSON, the seed counts
/// as blanking when it has an empty (or null) string at a path where the existing value has a non-empty
/// string. Properties the seed merely does not mention are NOT blanking here (a new seed version may
/// legitimately drop a property); numbers and booleans are never compared. The attribute is then
/// kept or replaced as a whole, never merged.
/// </para>
/// </remarks>
public static class SeedValueGuard
{
    /// <summary>
    /// Decides what to do with one attribute.
    /// </summary>
    /// <param name="valueType">The attribute's value type (selects which default entry an omitted attribute gets).</param>
    /// <param name="ownership">The effective ownership of the attribute on this type.</param>
    /// <param name="existingPresent">True when the existing entity carries a value slot for the attribute.</param>
    /// <param name="existingValue">The existing value (repository shape).</param>
    /// <param name="seedPresent">True when the seed declares the attribute.</param>
    /// <param name="seedValue">The seed value (transport shape).</param>
    /// <param name="policy">What to do when the seed blanks a non-empty value.</param>
    /// <param name="defaultValues">
    /// The CK default values of the attribute, <c>null</c> when it has none (AB#6395). An omitted seed
    /// attribute with a default is not blank: the import writes the default (the whole collection for
    /// <c>StringArray</c>/<c>IntArray</c>, the first entry otherwise). A seed that declares the attribute
    /// as empty is judged as before, because a declared null is written as null and the default is gone.
    /// </param>
    public static SeedValueVerdict Decide(
        AttributeValueTypesDto valueType,
        AttributeOwnershipDto ownership,
        bool existingPresent,
        object? existingValue,
        bool seedPresent,
        object? seedValue,
        RtImportBlankingPolicy policy,
        ICollection<object>? defaultValues = null)
    {

        if (!existingPresent)
        {
            return new SeedValueVerdict(SeedValueDecisionKind.TakeSeed, RtImportBlankingReason.None);
        }

        if (ownership.IsPreservedOnUpsert())
        {
            return new SeedValueVerdict(SeedValueDecisionKind.KeepExisting, RtImportBlankingReason.None);
        }

        if (IsEmpty(existingValue))
        {
            return new SeedValueVerdict(SeedValueDecisionKind.TakeSeed, RtImportBlankingReason.None);
        }

        RtImportBlankingReason reason;
        if (!seedPresent)
        {
            if (defaultValues is { Count: > 0 })
            {
                // AB#6395: the omitted attribute comes back as its CK default, it is not blank.
                if (ValuesEqual(existingValue, EffectiveDefault(valueType, defaultValues)))
                {
                    return new SeedValueVerdict(SeedValueDecisionKind.TakeSeed, RtImportBlankingReason.None);
                }

                reason = RtImportBlankingReason.ResetToDefault;
            }
            else
            {
                reason = RtImportBlankingReason.SeedOmitted;
            }
        }
        else if (IsEmpty(seedValue))
        {
            reason = RtImportBlankingReason.SeedEmpty;
        }
        else if (FindBlankedJsonLeaf(existingValue, seedValue) is { } jsonPath)
        {
            // AB#8263: the seed value itself is not empty; say which field it empties instead of "SeedEmpty".
            return new SeedValueVerdict(KindFor(policy), RtImportBlankingReason.SeedEmptiesJsonField)
            {
                JsonPath = jsonPath
            };
        }
        else
        {
            return new SeedValueVerdict(SeedValueDecisionKind.TakeSeed, RtImportBlankingReason.None);
        }

        return new SeedValueVerdict(KindFor(policy), reason);
    }

    private static SeedValueDecisionKind KindFor(RtImportBlankingPolicy policy) =>
        policy == RtImportBlankingPolicy.Allow ? SeedValueDecisionKind.TakeSeed : SeedValueDecisionKind.KeepExisting;

    /// <summary>
    /// The value the import materialises for an omitted attribute: the whole collection for
    /// <c>StringArray</c>/<c>IntArray</c>, the first entry for every other type (mirrors
    /// <c>RuntimeRepositoryBase.CreateTransientRtEntity</c>).
    /// </summary>
    internal static object? EffectiveDefault(AttributeValueTypesDto valueType, ICollection<object> defaultValues)
    {
        return valueType is AttributeValueTypesDto.StringArray or AttributeValueTypesDto.IntArray
            ? defaultValues
            : defaultValues.FirstOrDefault();
    }

    /// <summary>
    /// Value equality tolerant to the numeric CLR type (a stored <c>int</c> equals a default <c>0L</c>),
    /// element-wise for collections, ordinal for strings.
    /// </summary>
    internal static bool ValuesEqual(object? left, object? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        if (left is string || right is string)
        {
            return left is string a && right is string b && string.Equals(a, b, StringComparison.Ordinal);
        }

        if (left is IEnumerable le && right is IEnumerable re && left is not byte[] && right is not byte[])
        {
            var l = le.Cast<object?>().ToList();
            var r = re.Cast<object?>().ToList();
            return l.Count == r.Count && l.Zip(r).All(p => ValuesEqual(p.First, p.Second));
        }

        if (IsNumeric(left) && IsNumeric(right))
        {
            return LegacyNumeric.ToDecimal(left, System.Globalization.CultureInfo.InvariantCulture) ==
                   LegacyNumeric.ToDecimal(right, System.Globalization.CultureInfo.InvariantCulture);
        }

        return left.Equals(right);
    }

    private static bool IsNumeric(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or decimal
            or float or double;

    /// <summary>
    /// True when a value counts as empty: <c>null</c>, the empty string, an enumerable without
    /// elements, or a record (repository or transport shape) whose members are all empty or that has
    /// none. Numbers, booleans, enums, dates, time spans and every other scalar are never empty.
    /// </summary>
    public static bool IsEmpty(object? value)
    {
        switch (value)
        {
            case null:
                return true;
            case string s:
                return s.Length == 0;
            case RtRecordTcDto recordTc:
                return recordTc.Attributes.All(a => IsEmpty(a.Value));
            case RtRecord record:
                return record.Attributes.Values.All(IsEmpty);
            case byte[]:
                // Binary payloads are scalar values; only a null reference is empty.
                return false;
            case IEnumerable enumerable:
                return !enumerable.Cast<object?>().Any();
            default:
                return false;
        }
    }

    /// <summary>
    /// True when both values are JSON texts and the seed has an empty or null string at a path where
    /// the existing value has a non-empty string. Non-JSON or non-string values never match.
    /// </summary>
    internal static bool BlanksJsonLeaf(object? existingValue, object? seedValue) =>
        FindBlankedJsonLeaf(existingValue, seedValue) != null;

    /// <summary>
    /// The JSON path (<c>$.a.b[1]</c>) of the first string the seed empties where the existing value has a
    /// non-empty one, or <c>null</c> when both values are not JSON texts or nothing is emptied (AB#8263).
    /// </summary>
    internal static string? FindBlankedJsonLeaf(object? existingValue, object? seedValue)
    {
        if (existingValue is not string existingText || seedValue is not string seedText ||
            !LooksLikeJsonContainer(existingText) || !LooksLikeJsonContainer(seedText))
        {
            return null;
        }

        try
        {
            using var existingDoc = JsonDocument.Parse(existingText);
            using var seedDoc = JsonDocument.Parse(seedText);
            return FindBlankedJsonLeaf(existingDoc.RootElement, seedDoc.RootElement, "$");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool LooksLikeJsonContainer(string text)
    {
        var trimmed = text.AsSpan().Trim();
        return trimmed.Length > 1 && (trimmed[0] == '{' || trimmed[0] == '[');
    }

    /// <summary>
    /// <c>$.name</c> for a plain identifier, otherwise the bracket form <c>$['a.b']</c> with <c>'</c>, <c>\</c> and control
    /// characters escaped (RFC 9535), so a property name with dots, spaces or brackets cannot be misread as a nested path.
    /// </summary>
    internal static string AppendProperty(string path, string name)
    {
        var plain = name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') &&
                    name.All(c => char.IsLetterOrDigit(c) || c == '_');
        return plain ? $"{path}.{name}" : $"{path}['{EscapeBracketName(name)}']";
    }

    private static string EscapeBracketName(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length + 4);
        foreach (var c in name)
        {
            switch (c)
            {
                case '\\': builder.Append("\\\\"); break;
                case '\'': builder.Append("\\'"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                default:
                    if (char.IsControl(c))
                    {
                        builder.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    private static string? FindBlankedJsonLeaf(JsonElement existing, JsonElement seed, string path)
    {
        switch (seed.ValueKind)
        {
            case JsonValueKind.Object when existing.ValueKind == JsonValueKind.Object:
                foreach (var seedProperty in seed.EnumerateObject())
                {
                    if (existing.TryGetProperty(seedProperty.Name, out var existingProperty) &&
                        FindBlankedJsonLeaf(existingProperty, seedProperty.Value, AppendProperty(path, seedProperty.Name)) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            case JsonValueKind.Array when existing.ValueKind == JsonValueKind.Array:
                var existingItems = existing.EnumerateArray().ToList();
                var index = 0;
                foreach (var seedItem in seed.EnumerateArray())
                {
                    if (index < existingItems.Count &&
                        FindBlankedJsonLeaf(existingItems[index], seedItem, $"{path}[{index}]") is { } found)
                    {
                        return found;
                    }

                    index++;
                }

                return null;
            case JsonValueKind.String when existing.ValueKind == JsonValueKind.String:
                return seed.GetString()!.Length == 0 && existing.GetString()!.Length > 0 ? path : null;
            case JsonValueKind.Null when existing.ValueKind == JsonValueKind.String:
                return existing.GetString()!.Length > 0 ? path : null;
            default:
                return null;
        }
    }
}
