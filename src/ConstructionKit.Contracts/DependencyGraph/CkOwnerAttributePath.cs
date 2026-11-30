using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;

/// <summary>
///     Resolves a type's owner attribute path (<c>ownerAttributePath</c>, AB#4978) to its terminal attribute: the
///     dot-separated segments walk single-valued Record attributes, the last segment names the owner attribute. The
///     compiler admits a String terminal (one owner) or, since AB#9436, a StringArray terminal (an owner set, every
///     element owns the record). Used by the compiler (minimum engine version) and the runtime (owner-value rules).
/// </summary>
public static class CkOwnerAttributePath
{
    /// <summary>
    ///     The terminal attribute of <paramref name="ownerAttributePath" /> on <paramref name="type" />, or
    ///     <c>null</c> when a segment does not exist, a non-terminal segment is not a single-valued Record or its record
    ///     cannot be found. Segments match the attribute name exactly, then case-insensitively.
    /// </summary>
    /// <param name="type">The type (or record) the path starts at</param>
    /// <param name="ownerAttributePath">The owner attribute path, e.g. <c>OwnerUserIds</c> or <c>Owner.UserId</c></param>
    /// <param name="recordLookup">Finds the record graph of a Record attribute's value record</param>
    public static CkTypeAttributeGraph? ResolveTerminal(CkTypeWithAttributesGraph type, string ownerAttributePath,
        Func<CkId<CkRecordId>, CkTypeWithAttributesGraph?> recordLookup)
    {
        var segments = ownerAttributePath.Split('.').Select(s => s.Trim()).Where(s => s.Length > 0).ToArray();
        if (segments.Length == 0)
        {
            return null;
        }

        var scope = type;
        for (var i = 0; i < segments.Length; i++)
        {
            var attribute = FindAttribute(scope, segments[i]);
            if (attribute == null)
            {
                return null;
            }

            if (i == segments.Length - 1)
            {
                return attribute;
            }

            if (attribute.ValueType != AttributeValueTypesDto.Record || attribute.ValueCkRecordId == null)
            {
                return null;
            }

            var record = recordLookup(attribute.ValueCkRecordId);
            if (record == null)
            {
                return null;
            }

            scope = record;
        }

        return null; // unreachable: the loop returns at the last segment
    }

    /// <summary>
    ///     True when the terminal attribute of <paramref name="ownerAttributePath" /> is a StringArray, i.e. the
    ///     record has an owner set instead of a single owner.
    /// </summary>
    public static bool IsMultiValued(CkTypeWithAttributesGraph type, string ownerAttributePath,
        Func<CkId<CkRecordId>, CkTypeWithAttributesGraph?> recordLookup) =>
        ResolveTerminal(type, ownerAttributePath, recordLookup)?.ValueType == AttributeValueTypesDto.StringArray;

    private static CkTypeAttributeGraph? FindAttribute(CkTypeWithAttributesGraph scope, string segment)
    {
        if (scope.AllAttributesByName.TryGetValue(segment, out var exact))
        {
            return exact;
        }

        return scope.AllAttributesByName
            .FirstOrDefault(pair => string.Equals(pair.Key, segment, StringComparison.OrdinalIgnoreCase)).Value;
    }
}
