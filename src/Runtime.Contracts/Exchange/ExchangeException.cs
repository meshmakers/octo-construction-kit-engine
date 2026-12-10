using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Messages;

namespace Meshmakers.Octo.Runtime.Contracts.Exchange;

/// <summary>
/// Represents an exception that occurs during exchange operations.
/// </summary>
public class ExchangeException : PersistenceException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ExchangeException"/> class with a default message.
    /// </summary>
    public ExchangeException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExchangeException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">Message that describes the error.</param>
    public ExchangeException(string message) : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExchangeException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">Message that describes the error.</param>
    /// <param name="inner">Inner exception that is the cause of this exception.</param>
    public ExchangeException(string message, Exception inner) : base(message, inner)
    {
    }

    /// <summary>
    /// The stable message number of the error, when the failure has one (for example 6384 for the
    /// blueprint-lock protection), otherwise null.
    /// </summary>
    public int? MessageNumber { get; private init; }

    /// <summary>
    /// The machine-readable parts of the failure: the messages (one per offending entity) with their parameters
    /// (<c>rtId</c>, <c>ckTypeId</c>, <c>methodId</c>, <c>reason</c>), when the failure has them, otherwise empty.
    /// Tools branch on <see cref="MessageNumber"/> and these parameters, never on the text of <see cref="Exception.Message"/>.
    /// </summary>
    public IReadOnlyList<OperationMessage> Messages { get; private init; } = Array.Empty<OperationMessage>();

    /// <summary>
    /// Initializes a new instance of the <see cref="ExchangeException"/> class with a message number.
    /// </summary>
    /// <param name="message">Message that describes the error.</param>
    /// <param name="messageNumber">Stable message number of the error.</param>
    public ExchangeException(string message, int messageNumber) : base(message)
    {
        MessageNumber = messageNumber;
    }

    /// <summary>
    /// AB#6392: a user-initiated import would overwrite entities that are locked by a blueprint (opted-in
    /// types, <c>ProtectBlueprintLocked</c>). Raised before anything is written; lists every offender.
    /// </summary>
    internal static Exception BlueprintLockedEntities(int messageNumber, IReadOnlyList<string> offenders)
    {
        return new ExchangeException(
            $"Import rejected [{messageNumber}]: {offenders.Count} entit" +
            (offenders.Count == 1 ? "y is" : "ies are") +
            " locked by blueprint and cannot be overwritten by users (access denied). Nothing was written. " +
            $"Locked: {string.Join("; ", offenders)}", messageNumber);
    }

    /// <summary>
    /// A user-initiated import would create NEW entities of types whose static method declares
    /// <c>replacesGenericCreate</c>: only the method may create them, exactly as the GraphQL generic create refuses
    /// them. Raised before anything is written; one failure that lists every offender, each with its parameters.
    /// </summary>
    private const int MaxOffendersInMessage = 20;

    internal static Exception GenericCreateReplacedByMethod(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        var reason = first.Parameters.TryGetValue("reason", out var token) ? token : string.Empty;
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}] {reason}: {offenders.Count} new entit" +
            (offenders.Count == 1 ? "y" : "ies") +
            " cannot be created by an import because a method replaces the generic create of its type. " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// AB#7767: an import carries a value for an attribute that only a CK method may write (<c>access: Hidden</c> or
    /// <c>MethodOnly</c>). Raised before anything is written; one failure that lists every offender with its
    /// parameters (ckTypeId, attributePath, rtId).
    /// </summary>
    internal static Exception AttributeWriteRestricted(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}]: {offenders.Count} attribute value" +
            (offenders.Count == 1 ? "" : "s") +
            " cannot be written by an import because only a CK method may write them (access Hidden or MethodOnly). " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// AB#8141: a caller upsert writes a record array whose record has no usable record key while a stored element holds a
    /// value in a member that only a CK method may write; the elements cannot be matched, so the value would be lost.
    /// Raised before anything is written; parameters rtId, ckTypeId, path.
    /// </summary>
    internal static Exception RecordMemberNotPreservable(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException($"Import rejected [{first.MessageNumber}]: Nothing was written. {first.MessageText}",
            first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// AB#8042: a user-initiated import sets an identity association
    /// (<c>IdentityOwnedWrites</c>), which only the identity service writes. Raised before anything is written; one failure that
    /// lists every offender with its parameters (rtId, ckTypeId, path).
    /// </summary>
    internal static Exception IdentityOwnedWriteRestricted(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}]: {offenders.Count} value" +
            (offenders.Count == 1 ? "" : "s") +
            " cannot be written by a user-initiated import because only the identity service writes them " +
            "(use the identity REST API or the identity methods). " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// A user-initiated import writes entities (or association edges) of a type that no data policy and no
    /// <c>writeAccess</c> governs, and the initiating caller holds no role of the type's default writer set (Enforce).
    /// Raised before anything is written; one failure that lists every offender (message 178).
    /// </summary>
    internal static Exception DefaultWriteDenied(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}]: {offenders.Count} write" +
            (offenders.Count == 1 ? "" : "s") +
            " cannot be made by the initiating caller because it holds no role that may write the type. " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// AB#8574: a user-initiated import writes entities (or association edges) of a type whose <c>writeAccess</c> block does
    /// not admit the initiating caller. Raised before anything is written; one failure that lists every offender (message
    /// 144 with the type, the restricting type, the caller's principal kind and channel, and the admitted ones).
    /// </summary>
    internal static Exception TypeWriteAccessDenied(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}]: {offenders.Count} write" +
            (offenders.Count == 1 ? "" : "s") +
            " cannot be made by the initiating caller because the type restricts its writers (writeAccess). " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    /// <summary>
    /// A user-initiated import with the caller's roles writes entities the caller's data permissions do not
    /// allow: a type without a Write grant or a stored entity of another owner under an owned-only grant (message 4973),
    /// or an owner value that is not the caller under an owned-only grant (message 10106). Raised before anything of the
    /// bulk is written (the import transaction is aborted); one failure that lists every offender. The message number of
    /// the exception is the first offender's.
    /// </summary>
    internal static Exception DataPolicyWriteDenied(IReadOnlyList<OperationMessage> offenders)
    {
        var first = offenders[0];
        return new ExchangeException(
            $"Import rejected [{first.MessageNumber}]: {offenders.Count} write" +
            (offenders.Count == 1 ? "" : "s") +
            " are not allowed by the data permissions of the initiating caller. " +
            $"Nothing was written. {string.Join("; ", offenders.Take(MaxOffendersInMessage).Select(o => o.MessageText))}" +
            (offenders.Count > MaxOffendersInMessage
                ? $"; and {offenders.Count - MaxOffendersInMessage} more (see Messages)"
                : string.Empty), first.MessageNumber)
        {
            Messages = offenders
        };
    }

    internal static Exception AttributeNotFound<TKey>(RtCkId<CkAttributeId> modelAttributeId, string elementType, CkId<TKey> ckId)
        where TKey : IComparable<TKey>, ICkElementId
    {
        return new ExchangeException($"Attribute '{modelAttributeId}' does not exist at {elementType} '{ckId}'.");
    }

    internal static Exception StructuredValueForStringAttribute<TKey>(string attributeName, string elementType,
        CkId<TKey> ckId, string rejectedOperation = "Import")
        where TKey : IComparable<TKey>, ICkElementId
    {
        return new ExchangeException(
            $"{rejectedOperation} rejected: attribute '{attributeName}' of {elementType} '{ckId}' is a String, but the value is a list " +
            "or a record. Nothing was written; give the attribute a single text value.");
    }

    internal static Exception StructuredElementForStringArrayAttribute<TKey>(string attributeName, string elementType,
        CkId<TKey> ckId)
        where TKey : IComparable<TKey>, ICkElementId
    {
        return new ExchangeException(
            $"Import rejected: attribute '{attributeName}' of {elementType} '{ckId}' is a StringArray, but an element " +
            "is a list or a record. Nothing was written; give every element a single text value.");
    }

    internal static Exception NonRecordValueForRecordAttribute<TKey>(string attributeName, string elementType,
        CkId<TKey> ckId)
        where TKey : IComparable<TKey>, ICkElementId
    {
        return new ExchangeException(
            $"Import rejected: attribute '{attributeName}' of {elementType} '{ckId}' is a Record, but the value is " +
            "not a readable record. Nothing was written; give the value as a record with its ckRecordId.");
    }

    internal static Exception NonRecordElementForRecordArrayAttribute<TKey>(string attributeName, string elementType,
        CkId<TKey> ckId)
        where TKey : IComparable<TKey>, ICkElementId
    {
        return new ExchangeException(
            $"Import rejected: attribute '{attributeName}' of {elementType} '{ckId}' is a RecordArray, but the value " +
            "is not a list of records. Nothing was written; give the value as a list of records with their ckRecordId.");
    }

    internal static Exception MandatoryAttributesMissing(int entityCount, string violationSummary)
    {
        return new ExchangeException(
            $"Import rejected (strict mandatory validation): {entityCount} entit" +
            (entityCount == 1 ? "y is" : "ies are") +
            " missing mandatory attributes that have no default value or auto-increment reference. " +
            $"Nothing was written. {violationSummary}");
    }

    internal static Exception CkEnumIdNotDefined(CkTypeAttributeGraph ckTypeAttributeGraph)
    {
        return new ExchangeException($"CkEnumId is not defined for attribute '{ckTypeAttributeGraph.AttributeName}'.");
    }

    internal static Exception CkEnumIdNotFound(CkTypeAttributeGraph typeAttributeGraph)
    {
        return new ExchangeException($"CkEnumId '{typeAttributeGraph.ValueCkEnumId}' not found.");
    }

    internal static Exception CkEnumWithOutOfRange(CkTypeAttributeGraph typeAttributeGraph, object value)
    {
        return new ExchangeException($"Value '{value}' is out of range for CkEnum '{typeAttributeGraph.ValueCkEnumId}'.");
    }

    /// <summary>
    /// AB#8684: an Upsert replaces the whole stored entity; without the stored entities the runtime state, the tenant-owned
    /// values and the creation stamp cannot be carried over, so the import stops instead of overwriting them with the
    /// seed (nothing was written).
    /// </summary>
    internal static Exception CkTypeNotResolvableForUpsert(string tenantId, string ckTypeId, int entityCount)
    {
        return new ExchangeException(
            $"Import rejected: the CK type '{ckTypeId}' of {entityCount} imported entity(ies) is unknown in tenant " +
            $"'{tenantId}', even after reloading the CK cache, so the stored runtime state of these entities cannot be " +
            "kept by the upsert. Nothing was written; check that the tenant has the CK model of this type.");
    }

    internal static Exception StoredStateNotReadable(string tenantId, string ckTypeId, Exception innerException)
    {
        return new ExchangeException(
            $"Import rejected: the stored entities of type '{ckTypeId}' in tenant '{tenantId}' could not be read, so " +
            "their runtime state, tenant-owned values and creation stamp cannot be kept by the upsert. Nothing was " +
            $"written; retry the import. Cause: {innerException.Message}", innerException);
    }

    internal static Exception BulkImportError(Exception innerException)
    {
        return new ExchangeException($"Bulk import failed: {innerException.Message}", innerException);
    }

    internal static Exception CkModelsMissing(string tenantId, ICollection<CkModelId> ckModelIds)
    {
        return new ExchangeException($"Models '{string.Join(", ", ckModelIds)}' are missing in tenant '{tenantId}'.");
    }

    internal static Exception CkModelsMissing(string tenantId, ICollection<CkModelIdVersionRange> ckModelIdRanges)
    {
        return new ExchangeException($"No models satisfying '{string.Join(", ", ckModelIdRanges)}' found in tenant '{tenantId}'.");
    }
}
