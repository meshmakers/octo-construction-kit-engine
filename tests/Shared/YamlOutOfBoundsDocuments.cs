using System.Text;

namespace Meshmakers.Octo.ConstructionKit.Tests.Shared;

/// <summary>YAML documents outside the bounds of <c>YamlDocumentGuard</c>, and the encodings they are read in.</summary>
internal static class YamlOutOfBoundsDocuments
{
    public const string RecursiveValue = nameof(RecursiveValue);
    public const string RecursiveSequence = nameof(RecursiveSequence);
    public const string RecursiveBranching = nameof(RecursiveBranching);
    public const string RecursiveKey = nameof(RecursiveKey);
    public const string ForwardAlias = nameof(ForwardAlias);
    public const string DeepNesting = nameof(DeepNesting);
    public const string VeryDeepNesting = nameof(VeryDeepNesting);
    public const string DeepAliasChain = nameof(DeepAliasChain);
    public const string NodeExpansion = nameof(NodeExpansion);
    public const string TextExpansion = nameof(TextExpansion);

    public static readonly string[] All =
    [
        RecursiveValue, RecursiveSequence, RecursiveBranching, RecursiveKey, ForwardAlias, DeepNesting,
        VeryDeepNesting, DeepAliasChain, NodeExpansion, TextExpansion
    ];

    /// <summary>The document as the value of one mapping entry <c>probe</c>, without a trailing line break.</summary>
    public static string Create(string name) => name switch
    {
        RecursiveValue => "probe: &a\n  b: *a",
        RecursiveSequence => "probe: &a [1, *a]",
        RecursiveBranching => "probe: &a [*a, *a, *a]",
        RecursiveKey => "probe: &a\n  ? *a\n  : 1",
        ForwardAlias => "probe: [*a, &a 1]",
        // 100 levels with the root mapping, one more than allowed.
        DeepNesting => Nested(99),
        VeryDeepNesting => Nested(20_000),
        DeepAliasChain => AliasChain(150),
        NodeExpansion => NestedAliases(levels: 12, width: 10),
        TextExpansion => RepeatedText(length: 100_000, uses: 50_000),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null)
    };

    public const string Utf8 = nameof(Utf8);
    public const string Utf8Bom = nameof(Utf8Bom);
    public const string Utf8TwoBoms = nameof(Utf8TwoBoms);
    public const string Utf16 = nameof(Utf16);
    public const string Utf16BigEndian = nameof(Utf16BigEndian);
    public const string Utf32 = nameof(Utf32);
    public const string BomInside = nameof(BomInside);

    public static readonly string[] OtherEncodings =
        [Utf8Bom, Utf8TwoBoms, Utf16, Utf16BigEndian, Utf32, BomInside];

    /// <summary>The bytes of <paramref name="yaml" /> as a stream or a file holds them.</summary>
    public static byte[] Encode(string yaml, string encoding)
    {
        Encoding target = encoding switch
        {
            Utf16 => Encoding.Unicode,
            Utf16BigEndian => Encoding.BigEndianUnicode,
            Utf32 => Encoding.UTF32,
            _ => new UTF8Encoding(encoding is Utf8Bom or Utf8TwoBoms)
        };
        return [.. target.GetPreamble(), .. target.GetBytes(AsText(yaml, encoding))];
    }

    /// <summary>The text a caller passes who decoded such a file without dropping the byte order mark.</summary>
    public static string AsText(string yaml, string encoding) => encoding switch
    {
        Utf8 => yaml,
        BomInside => "# \uFEFF\n" + yaml,
        Utf8TwoBoms => "\uFEFF" + yaml,
        _ => yaml
    };

    /// <summary><paramref name="levels" /> flow sequences around a value, below the root mapping.</summary>
    public static string Nested(int levels) =>
        "probe: " + new string('[', levels) + "1" + new string(']', levels);

    /// <summary>Entry n wraps entry n-1: flat text, <paramref name="length" /> levels once the aliases are resolved.</summary>
    public static string AliasChain(int length)
    {
        var text = new StringBuilder("probe:\n  - &a0 [1]");
        for (var i = 1; i < length; i++)
        {
            text.Append($"\n  - &a{i} [*a{i - 1}]");
        }

        return text.ToString();
    }

    /// <summary>Nested aliases: <paramref name="width" /> to the power of <paramref name="levels" /> nodes.</summary>
    public static string NestedAliases(int levels, int width)
    {
        var text = new StringBuilder("probe:\n  - &a0 [" + string.Join(", ", Enumerable.Repeat("1", width)) + "]");
        for (var i = 1; i < levels; i++)
        {
            text.Append($"\n  - &a{i} [{string.Join(", ", Enumerable.Repeat($"*a{i - 1}", width))}]");
        }

        return text.ToString();
    }

    /// <summary>One long text used <paramref name="uses" /> times: few nodes, but the text is written out each time.</summary>
    public static string RepeatedText(int length, int uses) =>
        $"probe: [&a {new string('x', length)}, {string.Join(", ", Enumerable.Repeat("*a", uses))}]";
}
