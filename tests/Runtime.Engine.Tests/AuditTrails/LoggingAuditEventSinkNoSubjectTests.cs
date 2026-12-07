using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.AuditTrails;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Engine.AuditTrails;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Meshmakers.Octo.Runtime.Engine.Tests.AuditTrails;

/// <summary>
///     AB#10636: the engine's default audit sink writes the service log, and a service log line never names the caller's
///     subject (<c>sub</c>). Each test is one abuse case - a publisher of a data-permission event, a user token and a
///     client-credentials token, an aggregated summary, an event without a log form, a hostile client id - and proves
///     that no rendered line and no structured value of the line carries the subject, while the audit trail
///     (<see cref="AuditEvent.Message" />, the event repository's text) keeps it.
/// </summary>
public class LoggingAuditEventSinkNoSubjectTests
{
    /// <summary>A user token: <c>sub</c> is the user's id, <c>client_id</c> the application the user signed in with.</summary>
    private const string UserSubject = "9f1c2e7a-user-sub-4711";

    private const string UserClient = "octo-studio";

    /// <summary>
    ///     A client-credentials token: the session's subject is the service account's id, never to be logged either.
    /// </summary>
    private const string ServiceSubject = "6a0b3f11-service-account-sub-0815";

    private const string ServiceClient = "billing-service";

    public static TheoryData<string, string> Callers => new()
    {
        { UserSubject, UserClient },
        { ServiceSubject, ServiceClient },
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task ReadViolation_LogLineNamesTheClient_NeverTheSubject(string subject, string client)
    {
        var (sink, logger) = Create();

        await DataPermissionAudit.PublishReadViolationAsync(sink, "t1", subject, "Acc/Doc-1",
            DataPermissionAudit.Actions.Read, client);
        await DataPermissionAudit.PublishReadViolationAsync(sink, "t1", subject, "Acc/Doc-1",
            DataPermissionAudit.Actions.Delete, client);

        Assert.Equal(2, logger.Entries.Count);
        AssertNoSubject(logger, subject);
        Assert.All(logger.Entries, e => Assert.Contains($"Client '{client}' ", e.Text, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task WriteViolation_BothVariants_LogLineNamesTheClient_NeverTheSubject(string subject, string client)
    {
        var (sink, logger) = Create();

        await DataPermissionAudit.PublishWriteViolationAsync(sink, "t1", subject, "Acc/Doc-1", RtDataAction.Write,
            clientId: client);
        await DataPermissionAudit.PublishWriteViolationAsync(sink, "t1", subject, "Acc/Doc-1", RtDataAction.Delete,
            entityNotVisible: true, clientId: client);

        Assert.Equal(2, logger.Entries.Count);
        AssertNoSubject(logger, subject);
        Assert.All(logger.Entries, e => Assert.Contains($"Client '{client}' ", e.Text, StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task DefaultWriteViolation_ThroughTheWriteGuard_LogLineNamesTheClient_NeverTheSubject(string subject,
        string client)
    {
        // The reported path: DefaultWriteGuard (AuditOnly) -> DataPermissionAudit -> LoggingAuditEventSink.
        var (sink, logger) = Create();
        var ckTypeId = new RtCkId<CkTypeId>("Acc/Doc-1");
        var violation = new DefaultWriteViolation(new TypeWriteTarget(ckTypeId, null, "create"), ckTypeId, ["Writer"],
            RtDefaultWriteMode.AuditOnly);

        await DefaultWriteGuard.PublishAuditAsync([violation], "t1", subject, RtPrincipalKind.Interactive, ["Reader"],
            "studio", DefaultWriteGuard.PathWriteFunnel, sink, client);

        var entry = Assert.Single(logger.Entries);
        AssertNoSubject(logger, subject);
        Assert.Contains($"Client '{client}' (Interactive, roles: Reader, channel studio) performed 'create'", entry.Text,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task DefaultWriteViolation_AuditTrailKeepsTheSubject_LogFormDoesNot()
    {
        var capture = new CapturingSink();

        await DataPermissionAudit.PublishDefaultWriteViolationAsync(capture, "t1", UserSubject, "Interactive",
            ["Reader"], "Acc/Doc-1", "create", "write funnel", null, UserClient);

        var auditEvent = Assert.Single(capture.Events);
        Assert.Contains($"Subject '{UserSubject}'", auditEvent.Message, StringComparison.Ordinal);
        Assert.Equal(UserSubject, auditEvent.Metadata!["SubjectId"]);
        Assert.Equal(UserClient, auditEvent.Metadata["ClientId"]);
        Assert.NotNull(auditEvent.LogMessage);
        Assert.DoesNotContain(UserSubject, auditEvent.LogMessage, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task AggregatedSummary_WrittenToTheLog_NamesNoSubject(string subject, string client)
    {
        var logger = new CapturingLogger();
        var clock = new ManualTimeProvider();
        var sink = new AggregatingAuditEventSink(new LoggingAuditEventSink(logger),
            Options.Create(new AuditEventAggregationOptions { Window = TimeSpan.FromMinutes(15) }),
            NullLogger<AggregatingAuditEventSink>.Instance, clock);

        for (var i = 0; i < 5; i++)
        {
            await DataPermissionAudit.PublishReadViolationAsync(sink, "t1", subject, "Acc/Doc-1",
                DataPermissionAudit.Actions.Read, client);
        }

        clock.Advance(TimeSpan.FromMinutes(16));
        await sink.FlushDueAsync();

        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains("[aggregated: 4 more time(s)", logger.Entries[1].Text, StringComparison.Ordinal);
        AssertNoSubject(logger, subject);
    }

    [Fact]
    public async Task EventWithoutLogForm_CarryingTheSubjectInItsMetadata_HasTheSubjectWithheld()
    {
        // A publisher that forgot the log form: the sink still keeps the subject out of the line.
        var (sink, logger) = Create();

        await sink.PublishAsync(new AuditEvent("t1", AuditEventLevel.Warning, "Some.Category",
            $"Subject '{UserSubject}' did something")
        {
            Metadata = new Dictionary<string, object?> { ["SubjectId"] = UserSubject }
        }, TestContext.Current.CancellationToken);

        var entry = Assert.Single(logger.Entries);
        AssertNoSubject(logger, UserSubject);
        Assert.Contains($"Subject '{LoggingAuditEventSink.WithheldSubject}' did something", entry.Text,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("evil'client\nSubject 'forged'")]
    public async Task MissingOrHostileClientId_IsNamedNone_AndTheSubjectStaysOut(string? client)
    {
        var (sink, logger) = Create();

        await DataPermissionAudit.PublishWriteViolationAsync(sink, "t1", UserSubject, "Acc/Doc-1", RtDataAction.Write,
            clientId: client);

        var entry = Assert.Single(logger.Entries);
        AssertNoSubject(logger, UserSubject);
        Assert.StartsWith("Client 'none' performed", entry.Message, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', entry.Text);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task ViolationCounter_CarriesTheClientId_NeverTheSubject(string subject, string client)
    {
        var tenant = "no-sub-" + Guid.NewGuid().ToString("N");
        using var counter = new ViolationCounter(tenant);

        await DataPermissionAudit.PublishReadViolationAsync(null, tenant, subject, "Acc/Doc-1",
            DataPermissionAudit.Actions.Read, client);
        await DataPermissionAudit.PublishWriteViolationAsync(null, tenant, subject, "Acc/Doc-1", RtDataAction.Write,
            clientId: client);
        await DataPermissionAudit.PublishDefaultWriteViolationAsync(null, tenant, subject, "Client", [], "Acc/Doc-1",
            "create", "write funnel", null, client);

        Assert.Equal(3, counter.Tags.Count);
        Assert.All(counter.Tags, tags =>
        {
            Assert.Equal(client, tags["client_id"]);
            Assert.False(tags.ContainsKey("subject"));
            Assert.DoesNotContain(tags.Values, v => v is string s && s.Contains(subject, StringComparison.Ordinal));
        });
    }

    private static void AssertNoSubject(CapturingLogger logger, string subject)
    {
        Assert.NotEmpty(logger.Entries);
        foreach (var entry in logger.Entries)
        {
            Assert.DoesNotContain(subject, entry.Text, StringComparison.Ordinal);
            Assert.DoesNotContain(entry.Values,
                v => v.Value?.ToString()?.Contains(subject, StringComparison.Ordinal) == true);
        }
    }

    private static (LoggingAuditEventSink Sink, CapturingLogger Logger) Create()
    {
        var logger = new CapturingLogger();
        return (new LoggingAuditEventSink(logger), logger);
    }

    private sealed record LogEntry(LogLevel Level, string Text, string Message,
        IReadOnlyList<KeyValuePair<string, object?>> Values);

    private sealed class CapturingLogger : ILogger<LoggingAuditEventSink>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
            var message = values.FirstOrDefault(v => v.Key == "Message").Value?.ToString() ?? string.Empty;
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), message, values));
        }
    }

    private sealed class CapturingSink : IAuditEventSink
    {
        public List<AuditEvent> Events { get; } = [];

        public Task PublishAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(auditEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ManualTimer();

        private sealed class ManualTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class ViolationCounter : IDisposable
    {
        private readonly MeterListener _listener = new();

        public ViolationCounter(string tenant)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == DataPermissionAudit.MeterName &&
                    instrument.Name == DataPermissionAudit.ViolationsMetricName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                var map = new Dictionary<string, object?>();
                foreach (var tag in tags)
                {
                    map[tag.Key] = tag.Value;
                }

                if (Equals(map.GetValueOrDefault("tenant"), tenant))
                {
                    Tags.Add(map);
                }
            });
            _listener.Start();
        }

        public ConcurrentBag<Dictionary<string, object?>> Tags { get; } = [];

        public void Dispose() => _listener.Dispose();
    }
}
