using System.Globalization;
using System.Runtime.CompilerServices;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.ConstructionKit.Contracts.Serialization;

/// <summary>
///     The bounds of every YAML document the construction kit and runtime engines read. The text is scanned as a token
///     stream before it is loaded or deserialized; a document outside the bounds is refused with
///     <see cref="YamlDocumentRefusedException" />.
/// </summary>
/// <remarks>
///     <para>
///         A document may nest at most <see cref="MaxDepth" /> sequences and mappings, with every alias expanded where it
///         stands - the counting of <c>YamlToJsonConverter</c> in octo-sdk. An alias may only refer to an anchored node that
///         is complete, and a mapping key is a scalar.
///     </para>
///     <para>
///         What aliases add is limited by <see cref="MaxAliasNodes" /> and <see cref="MaxAliasCharacters" />. Only the
///         additional nodes and characters count: a document without aliases is as large as its text and is not limited here,
///         so a large runtime model stays importable.
///     </para>
/// </remarks>
public static class YamlDocumentGuard
{
    /// <summary>
    ///     Most nested sequences and mappings, aliases expanded; a scalar is not a level of its own. YamlDotNet refuses more
    ///     than 100 nested nodes and counts the innermost scalar, so this is the most it can load with a value inside.
    /// </summary>
    public const int MaxDepth = 99;

    /// <summary>Most nodes the aliases of one text, all its documents together, may add to what it spells out.</summary>
    public const long MaxAliasNodes = 200_000;

    /// <summary>Most scalar characters the aliases of one text, all its documents together, may add to what it spells out.</summary>
    public const long MaxAliasCharacters = 20_000_000;

    /// <summary>Loads <paramref name="yaml" /> into the representation model if it is within the bounds.</summary>
    /// <param name="yaml">The YAML text; it may hold several documents.</param>
    /// <returns>The loaded stream.</returns>
    /// <exception cref="YamlDocumentRefusedException">The document is outside the bounds.</exception>
    /// <exception cref="YamlException">The text is not well-formed YAML.</exception>
    public static YamlStream Load(string yaml)
    {
        EnsureWithinLimits(yaml);

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (InvalidOperationException e)
        {
            // How the loader reports its own depth limit. The scan refuses earlier; should the two ever count
            // differently, the refusal still has the documented type.
            throw DepthExceeded(Mark.Empty, e);
        }

        return stream;
    }

    /// <summary>
    ///     Checks <paramref name="yaml" /> without loading it. Text that is not well-formed ends the check without an
    ///     exception: whoever reads the text next reports the error at the same position and reads no further.
    /// </summary>
    /// <param name="yaml">The YAML text; it may hold several documents.</param>
    /// <exception cref="YamlDocumentRefusedException">The document is outside the bounds.</exception>
    /// <exception cref="YamlException">The text cannot be read as YAML at all.</exception>
    public static void EnsureWithinLimits(string yaml)
    {
        if (yaml == null)
        {
            throw new ArgumentNullException(nameof(yaml));
        }

        try
        {
            Scan(new Parser(new StringReader(yaml)));
        }
        catch (YamlDocumentRefusedException)
        {
            throw;
        }
        catch (YamlException)
        {
            // Not well-formed from here on.
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException)
        {
            // The parser reports some malformed texts with these instead of a YamlException.
            throw new YamlException($"The text cannot be read as YAML: {e.Message}", e);
        }
    }

    /// <summary>
    ///     Checks a node tree that was loaded without <see cref="Load" />, so that a walk over it ends: the same depth, alias
    ///     and key rules as for a text.
    /// </summary>
    /// <param name="root">The root of the tree.</param>
    /// <exception cref="YamlDocumentRefusedException">The tree is outside the bounds.</exception>
    public static void EnsureWithinLimits(YamlNode root)
    {
        if (root == null)
        {
            throw new ArgumentNullException(nameof(root));
        }

        new TreeCheck().Visit(root, 0, false);
    }

    /// <summary>
    ///     Iterative; holds only the measures of every anchor and the open collections.
    /// </summary>
    private static void Scan(IParser parser)
    {
        var anchors = new Dictionary<string, Measure>(StringComparer.Ordinal);
        var open = new Stack<OpenCollection>();
        long aliasNodes = 0;
        long aliasCharacters = 0;

        while (parser.MoveNext())
        {
            switch (parser.Current)
            {
                case DocumentStart:
                    // Anchors are scoped to their document.
                    anchors.Clear();
                    break;

                case Scalar scalar:
                {
                    var measure = new Measure(1, scalar.Value.Length, 0);
                    AddChild(open, measure);
                    if (!scalar.Anchor.IsEmpty)
                    {
                        anchors[scalar.Anchor.Value] = measure;
                    }

                    break;
                }

                case NodeEvent start and (SequenceStart or MappingStart):
                    RefuseCollectionAsKey(open, start.Start);
                    if (!start.Anchor.IsEmpty)
                    {
                        // The name stands for the new node from here on, which is not complete yet.
                        anchors.Remove(start.Anchor.Value);
                    }

                    open.Push(new OpenCollection(start.Anchor.IsEmpty ? null : start.Anchor.Value,
                        start is MappingStart));
                    if (open.Count > MaxDepth)
                    {
                        throw DepthExceeded(start.Start);
                    }

                    break;

                case SequenceEnd or MappingEnd when open.Count > 0:
                {
                    var completed = open.Pop();
                    var measure = completed.Complete();
                    if (completed.Anchor != null)
                    {
                        anchors[completed.Anchor] = measure;
                    }

                    AddChild(open, measure);
                    break;
                }

                case AnchorAlias alias:
                {
                    if (!anchors.TryGetValue(alias.Value.Value, out var anchored))
                    {
                        throw AliasRefused(alias.Start);
                    }

                    if (anchored.Height > 0)
                    {
                        RefuseCollectionAsKey(open, alias.Start);
                    }

                    if (open.Count + anchored.Height > MaxDepth)
                    {
                        throw DepthExceeded(alias.Start);
                    }

                    // The alias itself is written in the text, so it pays for one node.
                    aliasNodes += anchored.Nodes - 1;
                    aliasCharacters += anchored.Characters;
                    ThrowIfExpanded(aliasNodes, aliasCharacters, alias.Start);
                    AddChild(open, anchored);
                    break;
                }
            }
        }
    }

    private static void AddChild(Stack<OpenCollection> open, Measure child)
    {
        if (open.Count > 0)
        {
            open.Peek().Add(child);
        }
    }

    private static void RefuseCollectionAsKey(Stack<OpenCollection> open, Mark position)
    {
        if (open.Count > 0 && open.Peek().ExpectsKey)
        {
            throw KeyRefused(position);
        }
    }

    private static void ThrowIfExpanded(long nodes, long characters, Mark position)
    {
        if (nodes > MaxAliasNodes)
        {
            throw new YamlDocumentRefusedException(YamlDocumentRefusal.AliasExpansion,
                $"The aliases of the YAML document add more than {Format(MaxAliasNodes)} nodes{At(position)}. " +
                "Write repeated parts out instead of nesting aliases, or split the document.");
        }

        if (characters > MaxAliasCharacters)
        {
            throw new YamlDocumentRefusedException(YamlDocumentRefusal.AliasExpansion,
                $"The aliases of the YAML document add more than {Format(MaxAliasCharacters)} characters of text" +
                $"{At(position)}. Shorten the repeated text, or split the document.");
        }
    }

    private static YamlDocumentRefusedException DepthExceeded(Mark position, Exception? inner = null) =>
        new(YamlDocumentRefusal.Depth,
            $"The YAML document nests more than {MaxDepth} sequences and mappings, aliases expanded{At(position)}.",
            inner);

    private static YamlDocumentRefusedException AliasRefused(Mark position) =>
        new(YamlDocumentRefusal.Alias,
            "The YAML document uses an alias inside the node it refers to, or before that node is defined" +
            $"{At(position)}.");

    private static YamlDocumentRefusedException KeyRefused(Mark position) =>
        new(YamlDocumentRefusal.MappingKey,
            $"The YAML document uses a sequence or mapping as a mapping key{At(position)}; a key is a scalar.");

    private static string Format(long number) => number.ToString("N0", CultureInfo.InvariantCulture);

    // The position, never the text: a document can hold credentials.
    private static string At(Mark position) =>
        position.Equals(Mark.Empty) ? string.Empty : $" (line {position.Line}, column {position.Column})";

    /// <summary>A completed node with every alias in it expanded.</summary>
    private readonly struct Measure(long nodes, long characters, int height)
    {
        public long Nodes { get; } = nodes;

        public long Characters { get; } = characters;

        /// <summary>Levels of sequences and mappings; 0 for a scalar.</summary>
        public int Height { get; } = height;
    }

    /// <summary>A sequence or mapping whose end the scan has not seen yet.</summary>
    private sealed class OpenCollection(string? anchor, bool isMapping)
    {
        private long _nodes = 1;
        private long _characters;
        private int _childHeight;
        private int _children;

        public string? Anchor { get; } = anchor;

        /// <summary>True when the next child is a mapping key.</summary>
        public bool ExpectsKey => isMapping && _children % 2 == 0;

        public void Add(Measure child)
        {
            _nodes += child.Nodes;
            _characters += child.Characters;
            _childHeight = Math.Max(_childHeight, child.Height);
            _children++;
        }

        public Measure Complete() => new(_nodes, _characters, _childHeight + 1);
    }

    /// <summary>
    ///     The check of a loaded tree. The loader keeps an alias as the anchored node itself, so what an alias adds is what is
    ///     visited below an anchored node that was visited before. The recursion ends at <see cref="MaxDepth" />.
    /// </summary>
    private sealed class TreeCheck
    {
        private readonly HashSet<YamlNode> _visited = new(ByReference.Instance);
        private long _aliasNodes;
        private long _aliasCharacters;

        public void Visit(YamlNode node, int depth, bool repeated)
        {
            var isAlias = !node.Anchor.IsEmpty && !_visited.Add(node);
            if (repeated || isAlias)
            {
                _aliasNodes += repeated ? 1 : 0;
                _aliasCharacters += (node as YamlScalarNode)?.Value?.Length ?? 0;
                ThrowIfExpanded(_aliasNodes, _aliasCharacters, node.Start);
            }

            repeated |= isAlias;
            if (node is YamlScalarNode)
            {
                return;
            }

            if (depth >= MaxDepth)
            {
                throw DepthExceeded(node.Start);
            }

            switch (node)
            {
                case YamlSequenceNode sequence:
                    foreach (var child in sequence.Children)
                    {
                        Visit(child, depth + 1, repeated);
                    }

                    break;
                case YamlMappingNode mapping:
                    foreach (var child in mapping.Children)
                    {
                        if (child.Key is not YamlScalarNode)
                        {
                            throw KeyRefused(child.Key.Start);
                        }

                        Visit(child.Key, depth + 1, repeated);
                        Visit(child.Value, depth + 1, repeated);
                    }

                    break;
            }
        }
    }

    /// <summary>Nodes compare by content, recursively; the check needs identity.</summary>
    private sealed class ByReference : IEqualityComparer<YamlNode>
    {
        public static readonly ByReference Instance = new();

        public bool Equals(YamlNode? x, YamlNode? y) => ReferenceEquals(x, y);

        public int GetHashCode(YamlNode node) => RuntimeHelpers.GetHashCode(node);
    }
}
