using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.SemVer;

namespace Meshmakers.Octo.ConstructionKit.Engine.SemVer;

/// <summary>
///     Generates and updates <c>CHANGELOG.md</c> content from a classified model diff.
///     Pure string-to-string transformation — the caller owns all file IO.
/// </summary>
public interface ICkChangelogGenerator
{
    /// <summary>
    ///     Returns the changelog content with the section of the given version created or
    ///     replaced. Sections of other versions are never rewritten (byte-identical); a repeated
    ///     run for the same version and changes is idempotent. New sections are inserted on top
    ///     (newest first).
    /// </summary>
    /// <param name="existingContent">The current changelog content; null when no changelog exists yet</param>
    /// <param name="version">The version the section is generated for (the declared model version)</param>
    /// <param name="date">The date rendered in the section heading</param>
    /// <param name="requiredLevel">The minimum bump level required by the diff</param>
    /// <param name="classifiedChanges">The classified changes of the diff</param>
    /// <param name="note">Optional note rendered below the heading (e.g. for a first publication)</param>
    /// <param name="acknowledgedChanges">
    ///     AB#6295: the changes the author acknowledged; rendered as the section "Acknowledged changes" with level and
    ///     reason. Null or empty adds nothing.
    /// </param>
    /// <returns>The updated changelog content</returns>
    string Generate(string? existingContent, CkVersion version, DateTime date, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note = null,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges = null);

    /// <summary>
    ///     As <see cref="Generate(string?, CkVersion, DateTime, CkSemVerLevel, IReadOnlyList{CkClassifiedModelChange}, string?, IReadOnlyList{CkAcknowledgedChange}?)" />,
    ///     plus the changelog fragments of the model (<see cref="CkChangelogFragments" />): their entries go under the
    ///     heading of their section. "Added" and "Changed" get them after the generated lines (a blank line between);
    ///     "Deprecated", "Removed", "Fixed" and "Security" follow all generated groups, in this order. Within a section
    ///     the entries are ordered by work item id, then file name, a blank line between two fragments - the order of
    ///     the shared collector. Without fragments the output is that of the overload without them, byte for byte.
    /// </summary>
    /// <param name="existingContent">The current changelog content; null when no changelog exists yet</param>
    /// <param name="version">The version the section is generated for (the declared model version)</param>
    /// <param name="date">The date rendered in the section heading</param>
    /// <param name="requiredLevel">The minimum bump level required by the diff</param>
    /// <param name="classifiedChanges">The classified changes of the diff</param>
    /// <param name="note">Optional note rendered below the heading (e.g. for a first publication)</param>
    /// <param name="acknowledgedChanges">The changes the author acknowledged; null or empty adds nothing</param>
    /// <param name="fragments">The fragments whose target is this changelog; null or empty adds nothing</param>
    /// <returns>The updated changelog content</returns>
    string Generate(string? existingContent, CkVersion version, DateTime date, CkSemVerLevel requiredLevel,
        IReadOnlyList<CkClassifiedModelChange> classifiedChanges, string? note,
        IReadOnlyList<CkAcknowledgedChange>? acknowledgedChanges, IReadOnlyList<CkChangelogFragment>? fragments);

    /// <summary>
    ///     True when <paramref name="existingContent" /> already has a section ("## &lt;version&gt; ...") of
    ///     <paramref name="version" />.
    /// </summary>
    /// <param name="existingContent">The current changelog content, or null</param>
    /// <param name="version">The version</param>
    /// <returns>Whether the section exists</returns>
    bool HasSection(string? existingContent, CkVersion version);

    /// <summary>
    ///     The non-blank lines of the section of <paramref name="version" /> in <paramref name="existingContent" /> that
    ///     the generator does not write (collected fragment text or hand-written text): a regeneration of the section
    ///     would lose them. Empty when the section does not exist or holds only generated lines.
    /// </summary>
    /// <param name="existingContent">The current changelog content, or null</param>
    /// <param name="version">The version</param>
    /// <returns>The lines a regeneration would lose</returns>
    IReadOnlyList<string> GetUngeneratedLines(string? existingContent, CkVersion version);
}
