using System.Diagnostics;
using System.Diagnostics.Metrics;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;

namespace Meshmakers.Octo.Runtime.Engine.AuditTrails;

/// <summary>
/// The audit events of AuditOnly data-permission violations (AB#4973, AB#7035) and their counter
/// (AB#7279). Every publisher (the read filter of the MongoDB repository, the write funnel and the
/// public permission check) builds its event here, so category, message, metadata, aggregation key
/// and metric stay identical. Each event carries an <see cref="AuditEvent.AggregationKey"/> of
/// (category, subject, CK type, action, variant): published through <see cref="AggregatingAuditEventSink"/>
/// the first occurrence is reported at once and repetitions as one summary per window, while
/// <see cref="Violations"/> counts every single occurrence.
/// </summary>
/// <remarks>
/// Hosts must register <see cref="MeterName"/> with their meter provider (octo-common-services
/// <c>ObservabilityBuilder</c>) - an unregistered meter drops every measurement silently (AB#5430). The
/// counter's labels are tenant, client id, type and action (AB#10636: the client id replaced the subject, which a
/// metric never carries), so its series are bounded by the clients of a tenant; no per-entity or per-query value and no
/// <c>sub</c> is a label.
/// </remarks>
public static class DataPermissionAudit
{
    /// <summary>Audit category of a read violation (the read policy did not cover the caller).</summary>
    public const string ReadViolationCategory = "DataPermissions.ReadViolation";

    /// <summary>Audit category of a write violation (the write or delete policy did not cover the caller).</summary>
    public const string WriteViolationCategory = "DataPermissions.WriteViolation";

    /// <summary>
    /// Audit category of a default writer violation (no data policy and no <c>writeAccess</c> governs the type, and the
    /// caller holds no role of its writer set; AuditOnly mode of the default writer rule).
    /// </summary>
    public const string DefaultWriteViolationCategory = "DataPermissions.DefaultWriteViolation";

    /// <summary>
    /// Audit category of a default reader violation (AB#10501): no enforced data policy governs the type, and the caller
    /// holds no role of its reader set; AuditOnly mode of the default reader rule.
    /// </summary>
    public const string DefaultReadViolationCategory = "DataPermissions.DefaultReadViolation";

    /// <summary>Meter name.</summary>
    public const string MeterName = "Meshmakers.Octo.DataPermissions";

    /// <summary>Name of the violation counter.</summary>
    public const string ViolationsMetricName = "octo.datapermissions.audit.violations";

    private static readonly Meter Meter = new(MeterName, "1.0.0");

    /// <summary>
    /// Incremented on every AuditOnly data-permission violation, aggregated or not. Tags: <c>tenant</c>,
    /// <c>client_id</c> (the caller's client id through <see cref="RtLoggableCaller.ClientName" />, <c>none</c> when
    /// unknown; never the subject, AB#10636), <c>type</c> (CK type id) and <c>action</c> (<see cref="Actions"/>).
    /// </summary>
    public static readonly Counter<long> Violations = Meter.CreateCounter<long>(
        ViolationsMetricName,
        unit: "{violation}",
        description: "Count of AuditOnly data-permission violations (not blocked), including the aggregated ones.");

    /// <summary>Name of the decision counter of the default writer rule.</summary>
    public const string DefaultWriteDecisionsMetricName = "octo.datapermissions.default_write.decisions";

    /// <summary>
    /// Incremented once per write the default writer rule refuses (<c>outcome</c> = <c>denied</c>, Enforce) or would
    /// refuse (<c>would_deny</c>, AuditOnly). Tags: <c>outcome</c>, <c>writer_set</c> (<c>default</c> for the broad set,
    /// <c>type</c> for a replacement writer set of the type), <c>operation</c>, <c>path</c> and <c>principal_kind</c>;
    /// never tenant, subject, type or values. The staging counter before a cluster switches a mode to Enforce.
    /// </summary>
    public static readonly Counter<long> DefaultWriteDecisions = Meter.CreateCounter<long>(
        DefaultWriteDecisionsMetricName,
        unit: "{decision}",
        description: "Writes the default writer rule refused (denied) or would refuse (would_deny).");

    /// <summary>The action values of the events and of the <c>action</c> tag.</summary>
    public static class Actions
    {
        /// <summary>A query read entities of the type.</summary>
        public const string Read = "read";

        /// <summary>An update addressed entities of the type through the caller's read filter.</summary>
        public const string Update = "update";

        /// <summary>A replace addressed entities of the type through the caller's read filter.</summary>
        public const string Replace = "replace";

        /// <summary>A delete addressed entities of the type (read filter or delete policy).</summary>
        public const string Delete = "delete";

        /// <summary>A create or modification was checked against the write policy.</summary>
        public const string Write = "write";

        /// <summary>Maps a data-permission action to its tag value.</summary>
        public static string From(RtDataAction action) => action switch
        {
            RtDataAction.Read => Read,
            RtDataAction.Delete => Delete,
            _ => Write,
        };
    }

    /// <summary>
    /// Publishes (and counts) a read violation: <paramref name="subjectId" /> read, or addressed with the
    /// read filter of an update, replace or delete (<paramref name="action" />), entities of
    /// <paramref name="ckTypeId" /> without a read grant.
    /// </summary>
    /// <param name="auditEventSink">Sink; the event is only counted when <c>null</c>.</param>
    /// <param name="tenantId">Tenant.</param>
    /// <param name="subjectId">Caller; named only in the audit trail (<see cref="AuditEvent.Message" />).</param>
    /// <param name="ckTypeId">Semantic-versioned full name of the CK type.</param>
    /// <param name="action">One of <see cref="Actions"/>: read, update, replace or delete.</param>
    /// <param name="clientId">
    /// The caller's client id (<see cref="RtSecurityContext.ClientId" />); names the caller in the log form of the event
    /// (<see cref="AuditEvent.LogMessage" />) and in the counter's <c>client_id</c> tag, <c>none</c> when unknown.
    /// </param>
    public static Task PublishReadViolationAsync(IAuditEventSink? auditEventSink, string tenantId,
        string? subjectId, string ckTypeId, string action, string? clientId = null)
    {
        var subject = subjectId ?? "<unknown>";
        var client = RtLoggableCaller.ClientName(clientId);
        var message = action == Actions.Read
            ? $"{SubjectCaller(subject)} read protected type '{ckTypeId}' without a grant (AuditOnly policy — not blocked)."
            : $"{SubjectCaller(subject)} performed '{action}' on protected type '{ckTypeId}' without a read grant " +
              "(AuditOnly policy — not blocked).";
        var logMessage = action == Actions.Read
            ? $"{ClientCaller(client)} read protected type '{ckTypeId}' without a grant (AuditOnly policy — not blocked)."
            : $"{ClientCaller(client)} performed '{action}' on protected type '{ckTypeId}' without a read grant " +
              "(AuditOnly policy — not blocked).";
        return PublishAsync(auditEventSink, tenantId, ReadViolationCategory, subject, client, ckTypeId, action, null,
            message, logMessage);
    }

    /// <summary>
    /// Publishes (and counts) a write violation: <paramref name="subjectId" /> performed
    /// <paramref name="action" /> on <paramref name="ckTypeId" /> without a grant, or - with
    /// <paramref name="entityNotVisible" /> - changed an entity an AuditOnly read policy hides from it (AB#7126).
    /// </summary>
    /// <param name="auditEventSink">Sink; the event is only counted when <c>null</c>.</param>
    /// <param name="tenantId">Tenant.</param>
    /// <param name="subjectId">Caller; named only in the audit trail (<see cref="AuditEvent.Message" />).</param>
    /// <param name="ckTypeId">Semantic-versioned full name of the CK type.</param>
    /// <param name="action">Write or delete.</param>
    /// <param name="entityNotVisible">The visibility variant of the write funnel.</param>
    /// <param name="clientId">
    /// The caller's client id; names the caller in the log form of the event and in the counter's <c>client_id</c> tag.
    /// </param>
    public static Task PublishWriteViolationAsync(IAuditEventSink? auditEventSink, string tenantId,
        string? subjectId, string ckTypeId, RtDataAction action, bool entityNotVisible = false, string? clientId = null)
    {
        var subject = subjectId ?? "<unknown>";
        var client = RtLoggableCaller.ClientName(clientId);
        var message = WriteViolationText(SubjectCaller(subject), ckTypeId, action, entityNotVisible);
        var logMessage = WriteViolationText(ClientCaller(client), ckTypeId, action, entityNotVisible);
        return PublishAsync(auditEventSink, tenantId, WriteViolationCategory, subject, client, ckTypeId,
            Actions.From(action), entityNotVisible ? "not-visible" : null, message, logMessage);
    }

    /// <summary>
    /// Publishes (and counts) a violation of the default writer rule in AuditOnly: the caller wrote a type that no data
    /// policy and no <c>writeAccess</c> governs without a role of the type's writer set; Enforce would refuse it. The
    /// event names subject, principal kind, roles, type, operation, path and write channel, never a token; its log form
    /// (<see cref="AuditEvent.LogMessage" />) names the client id instead of the subject.
    /// </summary>
    /// <param name="auditEventSink">Sink; the event is only counted when <c>null</c>.</param>
    /// <param name="tenantId">Tenant.</param>
    /// <param name="subjectId">Caller; named only in the audit trail (<see cref="AuditEvent.Message" />).</param>
    /// <param name="principalKind">Interactive, Client or Unknown.</param>
    /// <param name="roles">The caller's role names.</param>
    /// <param name="ckTypeId">Semantic-versioned full name of the CK type.</param>
    /// <param name="operation">create, update, replace, delete, create or replace, association change.</param>
    /// <param name="path">The engine path: write funnel, filter write, bulk import or rt import.</param>
    /// <param name="writeChannel">The caller's write channel, if any.</param>
    /// <param name="clientId">
    /// The caller's client id; names the caller in the log form of the event and in the counter's <c>client_id</c> tag.
    /// </param>
    public static Task PublishDefaultWriteViolationAsync(IAuditEventSink? auditEventSink, string tenantId,
        string? subjectId, string principalKind, IReadOnlyCollection<string> roles, string ckTypeId, string operation,
        string path, string? writeChannel, string? clientId = null)
    {
        var subject = subjectId ?? "<unknown>";
        var client = RtLoggableCaller.ClientName(clientId);
        var action = operation == "delete" ? Actions.Delete : Actions.Write;
        var roleList = roles.Count == 0 ? "none" : string.Join(", ", roles.OrderBy(r => r, StringComparer.Ordinal));
        Violations.Add(1, ViolationTags(tenantId, client, ckTypeId, action));

        if (auditEventSink is null)
        {
            return Task.CompletedTask;
        }

        var details = $"performed '{operation}' on '{ckTypeId}' through the {path} without a role that may write it " +
                      "(default writer rule AuditOnly — not blocked).";
        var auditEvent = new AuditEvent(tenantId, AuditEventLevel.Warning, DefaultWriteViolationCategory,
            $"{SubjectCaller(subject)} ({principalKind}, roles: {roleList}) {details}")
        {
            LogMessage =
                $"{ClientCaller(client)} ({principalKind}, roles: {RtLoggableCaller.Roles(roles)}, channel " +
                $"{RtLoggableCaller.Name(writeChannel)}) {details}",
            Metadata = new Dictionary<string, object?>
            {
                ["SubjectId"] = subject,
                ["ClientId"] = client,
                ["PrincipalKind"] = principalKind,
                ["Roles"] = roleList,
                ["CkTypeId"] = ckTypeId,
                ["Action"] = operation,
                ["Path"] = path,
                ["WriteChannel"] = writeChannel ?? "none",
            },
            AggregationKey = $"{DefaultWriteViolationCategory}|{subject}|{ckTypeId}|{operation}|{path}",
        };
        return auditEventSink.PublishAsync(auditEvent);
    }

    /// <summary>
    /// Publishes (and counts) a violation of the default reader rule in AuditOnly (AB#10501): the caller read (or
    /// addressed with the read filter of an update, replace or delete) a type that no enforced data policy governs
    /// without a role of the type's reader set; Enforce would return 0 rows. The event names subject, principal kind,
    /// roles, type and path, never a token; its log form (<see cref="AuditEvent.LogMessage" />) names the client id
    /// instead of the subject. Aggregated per (tenant, subject, type, path) and window by the
    /// <see cref="AggregatingAuditEventSink" /> (15 minutes by default).
    /// </summary>
    /// <param name="auditEventSink">Sink; the event is only counted when <c>null</c>.</param>
    /// <param name="tenantId">Tenant.</param>
    /// <param name="subjectId">Caller; named only in the audit trail (<see cref="AuditEvent.Message" />).</param>
    /// <param name="principalKind">Interactive, Client or Unknown.</param>
    /// <param name="roles">The caller's role names.</param>
    /// <param name="ckTypeId">Semantic-versioned full name of the queried CK type.</param>
    /// <param name="path">One of <see cref="Actions" />: read (a query), update, replace or delete (their read filter).</param>
    /// <param name="clientId">
    /// The caller's client id; names the caller in the log form of the event and in the counter's <c>client_id</c> tag.
    /// </param>
    public static Task PublishDefaultReadViolationAsync(IAuditEventSink? auditEventSink, string tenantId,
        string? subjectId, string principalKind, IReadOnlyCollection<string> roles, string ckTypeId, string path,
        string? clientId = null)
    {
        var subject = subjectId ?? "<unknown>";
        var client = RtLoggableCaller.ClientName(clientId);
        Violations.Add(1, ViolationTags(tenantId, client, ckTypeId, path));

        if (auditEventSink is null)
        {
            return Task.CompletedTask;
        }

        var roleList = roles.Count == 0 ? "none" : string.Join(", ", roles.OrderBy(r => r, StringComparer.Ordinal));
        var details = path == Actions.Read
            ? $"read '{ckTypeId}' without a role that may read it (default reader rule AuditOnly - not blocked)."
            : $"performed '{path}' on '{ckTypeId}' without a role that may read it (default reader rule AuditOnly - " +
              "not blocked).";
        var auditEvent = new AuditEvent(tenantId, AuditEventLevel.Warning, DefaultReadViolationCategory,
            $"{SubjectCaller(subject)} ({principalKind}, roles: {roleList}) {details}")
        {
            LogMessage = $"{ClientCaller(client)} ({principalKind}, roles: {RtLoggableCaller.Roles(roles)}) {details}",
            Metadata = new Dictionary<string, object?>
            {
                ["SubjectId"] = subject,
                ["ClientId"] = client,
                ["PrincipalKind"] = principalKind,
                ["Roles"] = roleList,
                ["CkTypeId"] = ckTypeId,
                ["Action"] = path,
                ["Path"] = path,
            },
            AggregationKey = $"{DefaultReadViolationCategory}|{subject}|{ckTypeId}|{path}",
        };
        return auditEventSink.PublishAsync(auditEvent);
    }

    /// <summary>The caller as the audit trail names it: by its subject.</summary>
    private static string SubjectCaller(string subject) => $"Subject '{subject}'";

    /// <summary>The caller as a service log line names it: by its client id, never by its subject (AB#10636).</summary>
    private static string ClientCaller(string client) => $"Client '{client}'";

    private static string WriteViolationText(string caller, string ckTypeId, RtDataAction action,
        bool entityNotVisible) =>
        entityNotVisible
            ? $"{caller} performed '{action}' on an entity of protected type '{ckTypeId}' that it cannot " +
              "see (AuditOnly policy — not blocked)."
            : $"{caller} performed '{action}' on protected type '{ckTypeId}' without a grant " +
              "(AuditOnly policy — not blocked).";

    private static TagList ViolationTags(string tenantId, string client, string ckTypeId, string action) =>
        new()
        {
            { "tenant", tenantId },
            { "client_id", client },
            { "type", ckTypeId },
            { "action", action },
        };

    private static Task PublishAsync(IAuditEventSink? auditEventSink, string tenantId, string category,
        string subject, string client, string ckTypeId, string action, string? variant, string message,
        string logMessage)
    {
        Violations.Add(1, ViolationTags(tenantId, client, ckTypeId, action));

        if (auditEventSink is null)
        {
            return Task.CompletedTask;
        }

        var auditEvent = new AuditEvent(tenantId, AuditEventLevel.Warning, category, message)
        {
            LogMessage = logMessage,
            Metadata = new Dictionary<string, object?>
            {
                ["SubjectId"] = subject,
                ["ClientId"] = client,
                ["CkTypeId"] = ckTypeId,
                ["Action"] = action,
            },
            AggregationKey = variant is null
                ? $"{category}|{subject}|{ckTypeId}|{action}"
                : $"{category}|{subject}|{ckTypeId}|{action}|{variant}",
        };
        return auditEventSink.PublishAsync(auditEvent);
    }
}
