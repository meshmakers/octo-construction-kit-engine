using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.AuditTrails;

/// <summary>
/// Default <see cref="IAuditEventSink"/> implementation that writes audit events to
/// <see cref="ILogger{TCategoryName}"/> as structured log entries. Registered as the engine's
/// default so services that don't pull in <c>octo-common-services</c>' notification stack
/// still get audit events surfaced — just in the application log instead of the platform
/// event log.
/// </summary>
/// <remarks>
/// A service log line never names the caller's subject (<c>sub</c>, AB#10636): the sink writes
/// <see cref="AuditEvent.LogMessage"/>, which publishers that name a subject in <see cref="AuditEvent.Message"/>
/// set to a form naming the client id. An event without one is written with <see cref="AuditEvent.Message"/>, the
/// subject of its <c>SubjectId</c> metadata (if any) replaced with <see cref="WithheldSubject"/>; its metadata is not
/// written.
/// </remarks>
public sealed class LoggingAuditEventSink : IAuditEventSink
{
    /// <summary>What a log line says in place of a subject that reached a message without a log form.</summary>
    public const string WithheldSubject = "<subject withheld>";

    /// <summary>The metadata key under which publishers carry the subject of an event.</summary>
    public const string SubjectIdMetadataKey = "SubjectId";

    private readonly ILogger<LoggingAuditEventSink> _logger;

    /// <summary>Constructor.</summary>
    public LoggingAuditEventSink(ILogger<LoggingAuditEventSink> logger)
    {
        _logger = logger;
    }

    /// <inheritdoc />
    public Task PublishAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
    {
        var level = auditEvent.Level switch
        {
            AuditEventLevel.Information => LogLevel.Information,
            AuditEventLevel.Warning => LogLevel.Warning,
            AuditEventLevel.Error => LogLevel.Error,
            AuditEventLevel.Critical => LogLevel.Critical,
            _ => LogLevel.Information,
        };

        // Use the audit category as the first scoped value so structured-log consumers can
        // pivot on it. Tenant defaults to "<system>" so a single grep finds both system and
        // tenant-scoped entries.
        _logger.Log(level,
            "[Audit:{AuditCategory}] tenant={TenantId} {Message}",
            auditEvent.Category, auditEvent.TenantId ?? "<system>", LoggableMessage(auditEvent));
        return Task.CompletedTask;
    }

    /// <summary>
    /// The text a service log line carries for <paramref name="auditEvent"/>: its <see cref="AuditEvent.LogMessage"/>,
    /// otherwise its <see cref="AuditEvent.Message"/> with the subject of its <c>SubjectId</c> metadata withheld.
    /// </summary>
    internal static string LoggableMessage(AuditEvent auditEvent)
    {
        if (auditEvent.LogMessage != null)
        {
            return auditEvent.LogMessage;
        }

        if (auditEvent.Metadata != null &&
            auditEvent.Metadata.TryGetValue(SubjectIdMetadataKey, out var subject) &&
            subject is string subjectId && !string.IsNullOrWhiteSpace(subjectId))
        {
            return auditEvent.Message.Replace(subjectId, WithheldSubject, StringComparison.Ordinal);
        }

        return auditEvent.Message;
    }
}
