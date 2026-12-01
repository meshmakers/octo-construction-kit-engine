using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.StreamData;
using Microsoft.Extensions.Logging;

namespace Meshmakers.Octo.Runtime.Engine.Tests.StreamData;

/// <summary>
///     A failed table provisioning logs no archive id and no engine message at Warning or above: a caller of the
///     archive fallback path must not learn a target id through the service logs. The id stays at Debug.
/// </summary>
public class ArchiveLifecycleServiceLoggingTests
{
    private const string TenantId = "tenant-x";
    private static readonly OctoObjectId Rt = OctoObjectId.GenerateNewId();
    private static readonly RtCkId<CkTypeId> TargetType = new("Test", new CkTypeId("TempSensor"));

    private readonly IArchiveRuntimeStore _store = A.Fake<IArchiveRuntimeStore>();
    private readonly IStreamDataRepository _repo = A.Fake<IStreamDataRepository>();
    private readonly IArchiveAuditTrail _audit = A.Fake<IArchiveAuditTrail>();
    private readonly CapturingLogger<ArchiveLifecycleService> _logger = new();

    private ArchiveLifecycleService NewSut() => new(TenantId, _store, _repo, _audit, _logger);

    private void Stub(CkArchiveStatus status) =>
        A.CallTo(() => _store.GetAsync(Rt))
            .Returns(new ArchiveSnapshot(Rt, TargetType, status, null, Array.Empty<CkArchiveColumnSpec>()));

    // The engine message names the table, which is derived from the archive id, as a CrateDB error would.
    private void DdlFails() =>
        A.CallTo(() => _repo.EnsureArchiveCreatedAsync(A<ArchiveSnapshot>._))
            .Throws(new InvalidOperationException($"CREATE TABLE \"archive_{Rt}\" failed: boom"));

    [Theory]
    [InlineData(CkArchiveStatus.Created)]
    [InlineData(CkArchiveStatus.Disabled)]
    [InlineData(CkArchiveStatus.Failed)]
    public async Task Activate_DdlFails_LogsNoArchiveIdAtWarningOrAbove_AndStillFails(CkArchiveStatus from)
    {
        Stub(from);
        DdlFails();

        await Assert.ThrowsAsync<ArchiveActivationFailedException>(() => NewSut().ActivateAsync(Rt));

        AssertNoArchiveIdAtWarningOrAbove();
        Assert.Single(_logger.Entries, e => e.Level == LogLevel.Error);
        AssertIdAtDebug();
        A.CallTo(() => _store.SetStatusAsync(Rt, CkArchiveStatus.Failed, A<string?>._, A<IReadOnlyList<string>>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task RetryActivation_DdlFails_LogsNoArchiveIdAtWarningOrAbove_AndStillFails()
    {
        Stub(CkArchiveStatus.Failed);
        DdlFails();

        await Assert.ThrowsAsync<ArchiveActivationFailedException>(() => NewSut().RetryActivationAsync(Rt));

        AssertNoArchiveIdAtWarningOrAbove();
        AssertIdAtDebug();
        A.CallTo(() => _store.SetStatusAsync(Rt, CkArchiveStatus.Failed, A<string?>._, A<IReadOnlyList<string>>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task Activate_AlreadyActivated_ReconciliationFails_LogsNoArchiveIdAtWarningOrAbove_AndStaysActivated()
    {
        Stub(CkArchiveStatus.Activated);
        DdlFails();

        await Assert.ThrowsAsync<ArchiveActivationFailedException>(() => NewSut().ActivateAsync(Rt));

        AssertNoArchiveIdAtWarningOrAbove();
        AssertIdAtDebug();
        A.CallTo(() => _store.SetStatusAsync(A<OctoObjectId>._, A<CkArchiveStatus>._, A<string?>._,
            A<IReadOnlyList<string>>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Activate_DdlAndBookkeepingFail_LogsNoArchiveIdAtWarningOrAbove()
    {
        Stub(CkArchiveStatus.Created);
        DdlFails();
        A.CallTo(() => _store.SetStatusAsync(Rt, CkArchiveStatus.Failed, A<string?>._, A<IReadOnlyList<string>>._))
            .Throws(new InvalidOperationException($"write of archive {Rt} failed"));

        await Assert.ThrowsAsync<ArchiveActivationFailedException>(() => NewSut().ActivateAsync(Rt));

        AssertNoArchiveIdAtWarningOrAbove();
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Error));
        Assert.Equal(2, _logger.Entries.Count(e => e.Level == LogLevel.Debug && e.Message.Contains(Rt.ToString())));
    }

    private void AssertNoArchiveIdAtWarningOrAbove()
    {
        var id = Rt.ToString();
        var leaking = _logger.Entries
            .Where(e => e.Level >= LogLevel.Warning)
            .Where(e => e.Message.Contains(id) || e.Exception?.ToString().Contains(id) == true ||
                        e.State.Any(kv => kv.Value?.ToString()?.Contains(id) == true))
            .ToList();
        Assert.Empty(leaking);
    }

    private void AssertIdAtDebug() =>
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains(Rt.ToString()) &&
                                              e.Exception is not null);

    private sealed record LogEntry(
        LogLevel Level,
        string Message,
        Exception? Exception,
        IReadOnlyList<KeyValuePair<string, object?>> State);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => _entries.ToList();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception, values.ToList()));
        }
    }
}
