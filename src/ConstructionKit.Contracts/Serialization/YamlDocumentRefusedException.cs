using YamlDotNet.Core;

namespace Meshmakers.Octo.ConstructionKit.Contracts.Serialization;

/// <summary>Which rule of <see cref="YamlDocumentGuard" /> a document breaks.</summary>
public enum YamlDocumentRefusal
{
    /// <summary>More than <see cref="YamlDocumentGuard.MaxDepth" /> nested sequences and mappings.</summary>
    Depth,

    /// <summary>An alias refers to a node that is not complete where the alias stands.</summary>
    Alias,

    /// <summary>
    ///     The aliases add more than <see cref="YamlDocumentGuard.MaxAliasNodes" /> nodes or
    ///     <see cref="YamlDocumentGuard.MaxAliasCharacters" /> characters.
    /// </summary>
    AliasExpansion,

    /// <summary>A mapping key is a sequence or a mapping.</summary>
    MappingKey
}

/// <summary>
///     A YAML document outside the bounds of <see cref="YamlDocumentGuard" />. The message names the rule and the position and
///     never quotes the document. It is a <see cref="YamlException" />, so code that handles unreadable YAML handles it too.
/// </summary>
public sealed class YamlDocumentRefusedException : YamlException
{
    internal YamlDocumentRefusedException(YamlDocumentRefusal refusal, string message, Exception? innerException = null)
        : base(message, innerException!)
    {
        Refusal = refusal;
    }

    /// <summary>The rule the document breaks.</summary>
    public YamlDocumentRefusal Refusal { get; }
}
