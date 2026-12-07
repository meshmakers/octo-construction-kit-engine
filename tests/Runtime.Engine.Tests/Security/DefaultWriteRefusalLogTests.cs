using FakeItEasy;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Engine.Security;
using Microsoft.Extensions.Logging;
using Xunit;
using static Meshmakers.Octo.Runtime.Engine.Tests.Security.DefaultWriteTestModel;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     The service log line of the default writer rule (AB#10584): every refusal in Enforce is logged once per type,
///     operation and mode of a write call, with the same fields as the AuditOnly line (type, writer set, mode, outcome,
///     client id where known), and no line ever carries a user's <c>sub</c>, a token, an entity id or attribute values.
/// </summary>
public class DefaultWriteRefusalLogTests
{
    private const string Tenant = "tenant1";
    private const string ClientId = "pipeline-client";
    private const string UserSub = "3f6c1a2e-user-sub-4711";

    private static RtDefaultWritePolicy Policy(RtDefaultWriteMode mode, RtDefaultWriteMode typeRolesMode) =>
        new(mode, RtDefaultWritePolicy.DefaultRoles, RtDefaultWritePolicy.DefaultRolesByModel,
            RtDefaultWritePolicy.DefaultRolesByType, typeRolesMode);

    // A client-credentials caller: its subject is its client id, and the service sets ClientId from the client_id claim.
    private static RtSecurityContext ClientCaller() =>
        RtSecurityContext.ForUser(ClientId, [], RtPrincipalKind.Client) with { ClientId = ClientId };

    private static ICkCacheService Cache()
    {
        var cache = A.Fake<ICkCacheService>();
        Register(cache, Tenant);
        return cache;
    }

    private static TypeWriteTarget Create(string type) =>
        new(Rt(type), OctoObjectId.GenerateNewId(), TypeWriteAccessGuard.OperationCreate, ExactType: true);

    private static async Task<(CapturingLogger Logger, OperationResult Result, IReadOnlyList<DefaultWriteViolation>
            Violations)>
        RunAsync(RtDefaultWritePolicy policy, RtSecurityContext caller, params TypeWriteTarget[] targets)
    {
        var violations = DefaultWriteGuard.Find(Cache(), Tenant, caller, PolicyTable(), policy, targets);
        var logger = new CapturingLogger();
        var result = new OperationResult();
        await DefaultWriteGuard.ReportAsync(violations, Tenant, caller, DefaultWriteGuard.PathWriteFunnel, null,
            logger, result);
        return (logger, result, violations);
    }

    [Fact]
    public async Task Enforce_RoleLessClientCreateOfTypeWriterSetType_IsRefusedAndLoggedOnce()
    {
        // The observed case: TypeRolesMode=Enforce, a role-less client creates a HelmRepositoryConfiguration (179).
        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            ClientCaller(), Create(HelmRepositoryType));

        Assert.True(result.HasErrors);
        Assert.Equal(179, Assert.Single(result.Messages).MessageNumber);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.StartsWith("Default writer rule (Enforce, refused)", entry.Message);
        Assert.Equal("Enforce", entry.Value("Mode"));
        Assert.Equal("refused", entry.Value("Outcome"));
        Assert.Equal(ClientId, entry.Value("ClientId"));
        Assert.Equal("Client", entry.Value("PrincipalKind"));
        Assert.Equal("none", entry.Value("Roles"));
        Assert.Equal(TypeWriteAccessGuard.OperationCreate, entry.Value("Operation"));
        Assert.Contains(HelmRepositoryType, entry.Value("CkTypeId"));
        Assert.Equal("type", entry.Value("WriterSet"));
        Assert.Equal(DefaultWriteGuard.PathWriteFunnel, entry.Value("Path"));
    }

    [Fact]
    public async Task Enforce_BroadWriterSetRefusal_IsLoggedWithTheDefaultWriterSet()
    {
        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.Enforce, RtDefaultWriteMode.Enforce),
            ClientCaller(), Create(DashboardType));

        Assert.Equal(178, Assert.Single(result.Messages).MessageNumber);
        var entry = Assert.Single(logger.Entries);
        Assert.StartsWith("Default writer rule (Enforce, refused)", entry.Message);
        Assert.Equal("default", entry.Value("WriterSet"));
        Assert.Contains(DashboardType, entry.Value("CkTypeId"));
    }

    [Fact]
    public async Task AuditOnly_SameWrite_LogsTheSameFieldsWithItsModeAndPasses()
    {
        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.AuditOnly),
            ClientCaller(), Create(HelmRepositoryType));

        Assert.False(result.HasErrors);
        var entry = Assert.Single(logger.Entries);
        Assert.StartsWith("Default writer rule (AuditOnly, not blocked)", entry.Message);
        Assert.Equal("AuditOnly", entry.Value("Mode"));
        Assert.Equal("not blocked", entry.Value("Outcome"));
        Assert.Equal(ClientId, entry.Value("ClientId"));
        Assert.Equal("type", entry.Value("WriterSet"));
        Assert.Contains(HelmRepositoryType, entry.Value("CkTypeId"));
    }

    [Fact]
    public async Task Enforce_BatchOfOneTypeAndOperation_IsOneLine()
    {
        var targets = Enumerable.Range(0, 50).Select(_ => Create(HelmRepositoryType)).ToArray();

        var (logger, result, violations) =
            await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
                ClientCaller(), targets);

        Assert.Equal(50, violations.Count);
        Assert.Equal(50, result.Messages.Count);
        Assert.Single(logger.Entries);
    }

    [Fact]
    public async Task Enforce_UserCaller_LogsNeitherSubNorTokenNorEntityId()
    {
        // A signed-in user: its subject id is the token's sub; the line names no client id for it, and neither the
        // message nor any structured value carries the sub or the entity id. (The guard never receives a token.)
        var target = Create(HelmRepositoryType);
        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            RtSecurityContext.ForUser(UserSub, ["Reader"], RtPrincipalKind.Interactive), target);

        Assert.True(result.HasErrors);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal("none", entry.Value("ClientId"));
        Assert.Equal("Interactive", entry.Value("PrincipalKind"));
        Assert.DoesNotContain(UserSub, entry.Message);
        Assert.DoesNotContain(target.RtId!.Value.ToString(), entry.Message);
        Assert.All(entry.Values, v => Assert.NotEqual(UserSub, v.Value?.ToString()));
    }

    [Fact]
    public async Task AuditOnly_UserCaller_LogsNoSubEither()
    {
        var (logger, _, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.AuditOnly),
            RtSecurityContext.ForUser(UserSub, [], RtPrincipalKind.Interactive), Create(HelmRepositoryType));

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain(UserSub, entry.Message);
        Assert.Equal("none", entry.Value("ClientId"));
    }

    [Theory]
    [InlineData(ClientId, ClientId)]
    [InlineData(null, "none")]
    [InlineData("  ", "none")]
    [InlineData("bad\nclient", "bad_client")]
    [InlineData("bad\u2028client", "bad_client")]
    [InlineData("bad\u202Eclient", "bad_client")]
    [InlineData("a b'c", "a_b_c")]
    public void LoggableClientId_NamesTheClientIdOnly(string? clientId, string expected)
    {
        Assert.Equal(expected, DefaultWriteGuard.LoggableClientId(clientId));
    }

    [Fact]
    public async Task Enforce_DelegatedCallerOfKindClient_LogsItsClientIdNeverTheUsersSub()
    {
        // An on-behalf-of or impersonating token is rated principal kind Client, but its subject is the user's sub.
        var delegated = RtSecurityContext.ForUser(UserSub, ["Development"], RtPrincipalKind.Client) with
        {
            ClientId = "mcp-agent"
        };

        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            delegated, Create(HelmRepositoryType));

        Assert.True(result.HasErrors);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal("mcp-agent", entry.Value("ClientId"));
        Assert.DoesNotContain(UserSub, entry.Message);
        Assert.All(entry.Values, v => Assert.NotEqual(UserSub, v.Value?.ToString()));
    }

    [Fact]
    public async Task ClientCallerWithoutClientId_IsNamedNone_NotByItsSubject()
    {
        var (logger, _, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            RtSecurityContext.ForUser(UserSub, [], RtPrincipalKind.Client), Create(HelmRepositoryType));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal("none", entry.Value("ClientId"));
        Assert.DoesNotContain(UserSub, entry.Message);
    }

    [Fact]
    public async Task MixedCall_AuditOnlyViolationOfARefusedChangeSet_IsNotCalledNotBlocked()
    {
        // The broad set is AuditOnly (Dashboard), the type set Enforce (HelmRepositoryConfiguration): the whole change
        // set is refused, so the AuditOnly line must not claim the write went ahead.
        var (logger, result, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            ClientCaller(), Create(DashboardType), Create(HelmRepositoryType));

        Assert.True(result.HasErrors);
        Assert.Equal(2, logger.Entries.Count);
        Assert.Contains(logger.Entries, e => e.Message.StartsWith("Default writer rule (Enforce, refused)"));
        Assert.Contains(logger.Entries,
            e => e.Message.StartsWith("Default writer rule (AuditOnly, change set refused)") &&
                 e.Value("CkTypeId").Contains(DashboardType));
    }

    // AB#10592 abuse case (Tyr, engine#416): role names and the write channel are caller-derived; a role with a line
    // break, a paragraph separator or a bidi override cannot start a second line or reorder the line.
    [Fact]
    public async Task RoleNamesAndChannel_WithControlAndSeparatorCharacters_AreSanitized()
    {
        var caller = ClientCaller() with
        {
            Roles = ["Reader\nDefault writer rule (AuditOnly, not blocked): client 'admin'", "Ops\u2028x", "R\u202Etl"]
        };
        caller = caller.WithWriteChannel("System.Ai/Tools\r\nforged");

        var (logger, _, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            caller, Create(HelmRepositoryType));

        var entry = Assert.Single(logger.Entries);
        Assert.DoesNotContain('\n', entry.Message);
        Assert.DoesNotContain('\r', entry.Message);
        Assert.DoesNotContain('\u2028', entry.Message);
        Assert.DoesNotContain('\u202E', entry.Message);
        Assert.DoesNotContain("'admin'", entry.Value("Roles"));
        Assert.Contains("Ops_x", entry.Value("Roles"));
        Assert.Equal("System.Ai/Tools__forged", entry.Value("WriteChannel"));
    }

    // AB#10592 abuse case: an oversized client id or role name is cut; a token with very many roles stays one short line.
    [Fact]
    public async Task OversizedClientIdAndManyRoles_AreBounded()
    {
        var caller = RtSecurityContext.ForUser(UserSub, Enumerable.Range(0, 500).Select(i => $"Role{i:D3}"),
            RtPrincipalKind.Client) with { ClientId = new string('c', 5000) };

        var (logger, _, _) = await RunAsync(Policy(RtDefaultWriteMode.AuditOnly, RtDefaultWriteMode.Enforce),
            caller, Create(HelmRepositoryType));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(RtLoggableCaller.MaxLength, entry.Value("ClientId").Length);
        Assert.EndsWith(", +480 more", entry.Value("Roles"));
        Assert.True(entry.Message.Length < 1500, $"line length {entry.Message.Length}");
        Assert.DoesNotContain(UserSub, entry.Message);
    }

    internal sealed class CapturingLogger : ILogger
    {
        public List<Entry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add(new Entry(logLevel, formatter(state, exception),
                state as IReadOnlyList<KeyValuePair<string, object?>> ?? []));

        internal sealed record Entry(
            LogLevel Level,
            string Message,
            IReadOnlyList<KeyValuePair<string, object?>> Values)
        {
            public string Value(string key) =>
                Values.Single(v => v.Key == key).Value?.ToString() ?? throw new InvalidOperationException(key);
        }
    }
}
