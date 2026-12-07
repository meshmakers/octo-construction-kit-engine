using System.Collections;
using System.Text.Json;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;

namespace Meshmakers.Octo.Runtime.Contracts.Blueprints;

/// <summary>
///     One definition of how a host recognises a CK type or attribute in a blueprint seed, for every place that judges a
///     seed outside the import (an <see cref="IBlueprintSeedGuard" /> at install, a service that compares a tenant entity
///     with the installed seed later). Both sides must accept exactly the same ids: an id one side reads and the other
///     overlooks lets a seed pass the guard with a value the later check acts on.
/// </summary>
/// <remarks>
///     An id matches when it names the element of the model, ignoring versions: <c>Model/Element</c>,
///     <c>Model-1.2.3/Element-1</c>, or the element name alone (<c>Element</c>, <c>Element-1</c>). The set is wider than
///     what the import accepts, which is fail-closed for both a guard (it sees every value the import could write) and a
///     comparison (see <see cref="FindDuplicateAttributes" />).
/// </remarks>
public static class BlueprintSeedElementIds
{
    /// <summary>
    ///     Whether <paramref name="ckId" /> names <paramref name="element" /> of <paramref name="model" />, ignoring
    ///     versions. A CK id without a model (<c>Element</c>) matches the element name alone when
    ///     <paramref name="allowUnqualified" /> is set.
    /// </summary>
    public static bool IsElement(string? ckId, string model, string element, bool allowUnqualified = false)
    {
        if (string.IsNullOrWhiteSpace(ckId))
        {
            return false;
        }

        var value = ckId.Trim();
        var slash = value.IndexOf('/');
        if (slash < 0)
        {
            return allowUnqualified &&
                   string.Equals(StripVersion(value, false), element, StringComparison.Ordinal);
        }

        var modelPart = StripVersion(value[..slash], true);
        var elementPart = StripVersion(value[(slash + 1)..], false);
        return string.Equals(modelPart, model, StringComparison.Ordinal) &&
               string.Equals(elementPart, element, StringComparison.Ordinal);
    }

    /// <summary>Whether the seed entity is of the type <paramref name="type" /> of <paramref name="model" />.</summary>
    public static bool IsType(RtEntityTcDto entity, string model, string type) =>
        IsElement(entity.CkTypeId?.ToString(), model, type);

    /// <summary>
    ///     Every attribute of the seed entity that names <paramref name="attribute" /> of <paramref name="model" />,
    ///     qualified or not. More than one is a seed the caller cannot read unambiguously: treat it as refused.
    /// </summary>
    public static IReadOnlyList<RtAttributeTcDto> FindAttributes(RtEntityTcDto entity, string model,
        string attribute) =>
        entity.Attributes
            .Where(a => IsElement(a.Id?.ToString(), model, attribute, allowUnqualified: true))
            .ToList();

    /// <summary>
    ///     The element names of <paramref name="model" /> that the seed entity sets more than once (for example
    ///     <c>System.Communication/GrantScope</c> next to <c>System.Communication-4.27.0/GrantScope</c>, or a qualified
    ///     and an unqualified id). Which of the values the import keeps is not defined, so a judge must refuse the entity.
    /// </summary>
    public static IReadOnlyList<string> FindDuplicateAttributes(RtEntityTcDto entity, string model)
    {
        return entity.Attributes
            .Select(a => AttributeName(a.Id?.ToString(), model))
            .Where(name => name != null)
            .GroupBy(name => name!, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    ///     A string-array attribute value of a seed entity as a list: entries trimmed, blank entries dropped. A single
    ///     string counts as one entry; <c>null</c> is empty. Every host that reads a string array out of a seed (a guard at
    ///     install, a comparison later) reads it with this method, so both see the same entries.
    /// </summary>
    public static IReadOnlyList<string> ReadStrings(object? value)
    {
        IEnumerable<string?> items = value switch
        {
            null => [],
            string text => [text],
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Select(e =>
                e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString()),
            JsonElement json => [json.ToString()],
            IEnumerable enumerable => enumerable.Cast<object?>().Select(o => o?.ToString()),
            _ => [value.ToString()]
        };
        return items.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList();
    }

    /// <summary>
    ///     The version-less element name of an attribute id of <paramref name="model" /> (or of an unqualified id);
    ///     <c>null</c> for an id of another model.
    /// </summary>
    private static string? AttributeName(string? ckId, string model)
    {
        if (string.IsNullOrWhiteSpace(ckId))
        {
            return null;
        }

        var value = ckId.Trim();
        var slash = value.IndexOf('/');
        if (slash < 0)
        {
            return StripVersion(value, false);
        }

        return string.Equals(StripVersion(value[..slash], true), model, StringComparison.Ordinal)
            ? StripVersion(value[(slash + 1)..], false)
            : null;
    }

    private static string StripVersion(string value, bool dotted)
    {
        var dash = value.LastIndexOf('-');
        if (dash <= 0)
        {
            return value;
        }

        var suffix = value[(dash + 1)..];
        var isVersion = suffix.Length > 0 && suffix.All(c => char.IsDigit(c) || (dotted && c == '.'));
        return isVersion ? value[..dash] : value;
    }
}
