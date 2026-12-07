using System.Security.Claims;

namespace Meshmakers.Octo.Runtime.Contracts;

/// <summary>
///     The one rule by which services name a caller in a service log line: the OAuth client id of the caller's
///     token (<see cref="RtSecurityContext.ClientId" />), never its <c>sub</c>, and caller-derived names (client id, role
///     names, write channel) only in a form that cannot break, reorder, quote out of or flood a log line. Every service
///     that opens an engine session for a caller (asset repository, bot, mesh adapter, MCP, AI, communication controller)
///     uses this class, so the rule exists once.
/// </summary>
/// <remarks>
///     <para>
///         Allowed characters (<see cref="IsLoggable" />): ASCII letters, digits and <c>. _ - : @ /</c>. Everything else -
///         blanks, quotes, parentheses, brackets, commas, control, format (bidi), line and paragraph separators
///         (U+2028/U+2029) and surrogate characters - is outside the list.
///     </para>
///     <para>
///         Two forms: <see cref="ClientIdOrNull" /> is strict and yields <c>null</c> for a value that is not loggable as a
///         whole (a session never carries a doctored client id; the line says <c>none</c>);
///         <see cref="Name" /> keeps the information of a role name or channel and replaces each character outside the
///         list with <c>_</c>. Both cut at <see cref="MaxLength" /> characters.
///     </para>
/// </remarks>
public static class RtLoggableCaller
{
    /// <summary>The longest caller-derived name a log line carries.</summary>
    public const int MaxLength = 128;

    /// <summary>What a log line says when a value is not known (or not loggable as a client id).</summary>
    public const string None = "none";

    /// <summary>The claim the client id is read from: exactly <c>client_id</c>, never <c>sub</c> or <c>azp</c>.</summary>
    public const string ClientIdClaimType = "client_id";

    /// <summary>
    ///     Whether <paramref name="c" /> may appear in a caller name of a log line: an allow-list, so no quote,
    ///     parenthesis, blank, control, format, separator or surrogate character can forge a field of a line.
    /// </summary>
    public static bool IsLoggable(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '.' or '_' or '-' or ':' or '@' or '/';

    /// <summary>
    ///     The client id as a session may carry it: <paramref name="clientId" /> unchanged when it is not blank, at most
    ///     <see cref="MaxLength" /> characters long and made only of <see cref="IsLoggable" /> characters; otherwise
    ///     <c>null</c> (the line names the client <see cref="None" />).
    /// </summary>
    public static string? ClientIdOrNull(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId) || clientId.Length > MaxLength || !clientId.All(IsLoggable))
        {
            return null;
        }

        return clientId;
    }

    /// <summary>
    ///     The OAuth client the caller's validated token was issued to: the value of its <c>client_id</c> claim, for
    ///     client-credentials, delegated (the acting service account) and user tokens (the application the user signed in
    ///     with) alike. Only the claim named exactly <c>client_id</c> counts (ordinal) - never <c>sub</c>, <c>azp</c> or
    ///     another claim - and only from authenticated identities of the principal. A token without one, with only blank
    ///     values or with several different values yields <c>null</c>, and so does a value <see cref="ClientIdOrNull" />
    ///     refuses.
    /// </summary>
    public static string? ClientIdFrom(ClaimsPrincipal? user)
    {
        if (user == null)
        {
            return null;
        }

        // Ordinal on purpose: ClaimsPrincipal.FindAll(string) ignores case and would take "Client_Id" as well.
        var values = user.Identities
            .Where(i => i.IsAuthenticated)
            .SelectMany(i => i.Claims)
            .Where(c => string.Equals(c.Type, ClientIdClaimType, StringComparison.Ordinal))
            .Select(c => c.Value)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return values.Count == 1 ? ClientIdOrNull(values[0]) : null;
    }

    /// <summary>
    ///     The client id as a log line names it: the value when <see cref="ClientIdOrNull" /> keeps it, otherwise
    ///     <see cref="None" /> - also for a value that reached a context without <c>WithClientId</c> (an <c>init</c> or a
    ///     deserialized job), so every line of one call names the same client.
    /// </summary>
    public static string ClientName(string? clientId) => ClientIdOrNull(clientId) ?? None;

    /// <summary>
    ///     A caller-derived name (role name, write channel) for a log line: <see cref="None" /> when blank,
    ///     otherwise every character outside <see cref="IsLoggable" /> replaced with <c>_</c> and cut at
    ///     <see cref="MaxLength" /> characters.
    /// </summary>
    public static string Name(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return None;
        }

        var length = Math.Min(value.Length, MaxLength);
        return string.Create(length, value, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = IsLoggable(source[i]) ? source[i] : '_';
            }
        });
    }

    /// <summary>
    ///     The role names of a caller for a log line: each through <see cref="Name" />, distinct, in ordinal order,
    ///     comma-separated; <see cref="None" /> when there is none. At most <paramref name="maxRoles" /> names, followed by
    ///     <c>+n more</c>, so a token with thousands of roles cannot flood a line.
    /// </summary>
    public static string Roles(IEnumerable<string>? roles, int maxRoles = 20)
    {
        var names = (roles ?? []).Where(r => !string.IsNullOrWhiteSpace(r)).Select(Name)
            .Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            return None;
        }

        return names.Count <= maxRoles
            ? string.Join(", ", names)
            : $"{string.Join(", ", names.Take(maxRoles))}, +{names.Count - maxRoles} more";
    }
}
