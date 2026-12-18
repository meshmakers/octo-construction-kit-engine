using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;

namespace Meshmakers.Octo.ConstructionKit.Contracts;

/// <summary>
///     Attributes whose stored value never leaves the platform through a
///     generic read path, although their CK assignment is not <c>access: Hidden</c>. Today this is the credential value of
///     the identity records: <c>System.Identity/Value</c>, the member <c>Value</c> of the records <c>Secret</c>
///     (<c>Client.Secrets[].Value</c>, <c>ApiResource.Secrets[].Value</c>: unsalted SHA-256 hashes of client and
///     introspection secrets) and <c>UserToken</c> (authenticator keys, already behind the Hidden <c>User.UserTokens</c>).
/// </summary>
/// <remarks>
///     <para>
///         <c>System/BlueprintBackup.SnapshotJson</c> (AB#11302) holds the values a blueprint update overwrote, of entities
///         the reader may have no right to. It is read through the blueprint snapshot API only and stays on this list until
///         a System version declares it <c>access: Hidden</c>.
///     </para>
///     <para>
///         <b>Read projection only.</b> A withheld attribute answers <c>false</c> to
///         <see cref="CkTypeAttributeGraph.IsReadableOutsideMethod" /> and <see cref="CkTypeAttributeGraph.IsExposedInOutput" />,
///         so every consumer that asks the graph treats it like a Hidden attribute when it reads: the GraphQL schema of
///         the asset repository (typed and generic), the query columns and filters, the RT export, the SDK DTO mapper, the
///         mesh adapter and the MCP server. Writes are unchanged (<see cref="CkTypeAttributeGraph.Access" /> keeps its
///         declared value): blueprint seeds, imports and the identity CK methods still store the value, and the identity
///         service reads it through its own system stores to authenticate clients.
///     </para>
///     <para>
///         <b>Temporary.</b> The next System.Identity major makes these assignments <c>access: Hidden</c> in the model
///         (<c>ckModel.yaml</c>, "NEXT MAJOR"); then this list is removed. Matching is by model name and attribute name,
///         without versions, so every System.Identity version is covered.
///     </para>
/// </remarks>
public static class WithheldAttributeValues
{
    /// <summary>The refusal reason the query guards report for a withheld attribute (logs, error extensions).</summary>
    public const string Reason = "credential-value";

    private const string IdentityModelName = "System.Identity";

    /// <summary>The attribute names (<c>Model/Attribute</c>, version-less) whose values are withheld.</summary>
    public static IReadOnlyList<string> AttributeIds { get; } = [$"{IdentityModelName}/Value", "System/BlueprintBackup.SnapshotJson"];

    /// <summary>
    ///     <c>true</c> when the value of this attribute never leaves the platform through a generic read path.
    /// </summary>
    public static bool IsWithheld(CkId<CkAttributeId>? ckAttributeId)
    {
        if (ckAttributeId == null || ckAttributeId.IsEmpty)
        {
            return false;
        }

        var id = $"{ckAttributeId.ModelId.Name}/{ckAttributeId.ElementId.Name}";
        foreach (var withheld in AttributeIds)
        {
            if (string.Equals(id, withheld, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     <c>true</c> when the value of this attribute assignment never leaves the platform through a generic read path.
    /// </summary>
    public static bool IsWithheld(CkTypeAttributeGraph? attribute) => attribute != null && IsWithheld(attribute.CkAttributeId);
}
