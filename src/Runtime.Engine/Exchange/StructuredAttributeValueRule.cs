using System.Collections;
using System.Text.Json;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using Newtonsoft.Json.Linq;

namespace Meshmakers.Octo.Runtime.Engine.Exchange;

/// <summary>
///     The one rule of the import and of every blueprint migration step: a String attribute holds a single text,
///     never a list or a record.
/// </summary>
internal static class StructuredAttributeValueRule
{
    public static bool IsStructuredValueForStringAttribute(CkTypeAttributeGraph typeAttributeGraph, object? value)
    {
        return typeAttributeGraph.ValueType == AttributeValueTypesDto.String && IsStructuredValue(value);
    }

    public static bool IsStructuredValue(object? value)
    {
        return value switch
        {
            null or string or JValue => false,
            JsonElement jsonElement => jsonElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object,
            RtRecordTcDto or IEnumerable => true,
            _ => false
        };
    }
}
