using System.Security.Claims;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Exchange;
using Xunit;

namespace Meshmakers.Octo.Runtime.Engine.Tests.Security;

/// <summary>
///     AB#10592: the one rule by which every service names a caller in a log line. Invariants: the client id is the value
///     of the validated token's <c>client_id</c> claim only (never <c>sub</c> or another claim), a value that could
///     forge, reorder or flood a line never reaches a session (<see cref="RtLoggableCaller.ClientIdOrNull" />), and role
///     names and channels are reduced to the same character allow-list and length (<see cref="RtLoggableCaller.Name" />).
/// </summary>
public class RtLoggableCallerTests
{
    private const string UserSub = "65f0c0ffee65f0c0ffee1046";

    private static ClaimsPrincipal Authenticated(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "Bearer"));

    public static TheoryData<string> UnloggableClientIds => new()
    {
        "probe\r\nDefault writer rule (AuditOnly, not blocked): client 'admin'",
        "probe\nforged",
        "probe\u0000nul",
        "tab\tclient",
        "probe\u001b[31mred",
        "probe\u2028forged",
        "probe\u2029forged",
        "probe\u202Edesrever",
        "probe\u200Bzero-width",
        "svc' (Client, roles: TenantManagement) operation 'read",
        "two words",
        "probe\uD800lone-surrogate",
        "caf\u00E9",
        new string('a', RtLoggableCaller.MaxLength + 1)
    };

    [Theory]
    [MemberData(nameof(UnloggableClientIds))]
    public void ClientIdOrNull_RefusesAValueThatCouldForgeOrFloodALine(string clientId)
    {
        Assert.Null(RtLoggableCaller.ClientIdOrNull(clientId));
        Assert.Null(RtSecurityContext.ForUser(UserSub, []).WithClientId(clientId).ClientId);
        Assert.Null(RtImportCallerContext.UserInitiated(UserSub).WithClientId(clientId).ClientId);
    }

    [Theory]
    [InlineData("octo-studio")]
    [InlineData("pipeline_sa.test-1")]
    [InlineData("urn:octo:client/adapter@tenant")]
    public void ClientIdOrNull_KeepsAnAllowedValue(string clientId)
    {
        Assert.Equal(clientId, RtLoggableCaller.ClientIdOrNull(clientId));
        Assert.Equal(clientId, RtSecurityContext.ForUser(UserSub, []).WithClientId(clientId).ClientId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void ClientIdOrNull_Blank_IsNull(string? clientId)
    {
        Assert.Null(RtLoggableCaller.ClientIdOrNull(clientId));
    }

    [Fact]
    public void ClientIdFrom_ReadsOnlyTheClientIdClaim_NeverTheSub()
    {
        Assert.Equal("pipeline-sa", RtLoggableCaller.ClientIdFrom(Authenticated(("sub", UserSub),
            ("act", "pipeline-sa"), ("client_id", "pipeline-sa"))));
        Assert.Null(RtLoggableCaller.ClientIdFrom(Authenticated(("sub", UserSub), ("amr", "pwd"))));
    }

    [Theory]
    [InlineData("azp")]
    [InlineData("Client_Id")]
    [InlineData("CLIENT_ID")]
    [InlineData("sub")]
    [InlineData(ClaimTypes.NameIdentifier)]
    public void ClientIdFrom_AnotherClaimName_IsNeverTaken(string claimType)
    {
        Assert.Null(RtLoggableCaller.ClientIdFrom(Authenticated((claimType, "spoofed-client"))));
    }

    [Fact]
    public void ClientIdFrom_TwoDifferentValues_OrAnUnauthenticatedIdentity_NameNoClient()
    {
        Assert.Null(RtLoggableCaller.ClientIdFrom(Authenticated(("client_id", "a"), ("client_id", "b"))));
        Assert.Null(RtLoggableCaller.ClientIdFrom(new ClaimsPrincipal(
            new ClaimsIdentity([new Claim("client_id", "unvalidated")]))));
        Assert.Null(RtLoggableCaller.ClientIdFrom(null));
    }

    [Theory]
    [InlineData(null, "none")]
    [InlineData(" ", "none")]
    [InlineData("TenantManagement", "TenantManagement")]
    [InlineData("Reader\r\nforged", "Reader__forged")]
    [InlineData("Ops\u2028x", "Ops_x")]
    [InlineData("R\u202Etl", "R_tl")]
    [InlineData("a b'c", "a_b_c")]
    public void Name_ReplacesEveryCharacterOutsideTheAllowList(string? value, string expected)
    {
        Assert.Equal(expected, RtLoggableCaller.Name(value));
    }

    [Fact]
    public void Name_CutsAtTheMaximumLength()
    {
        Assert.Equal(RtLoggableCaller.MaxLength, RtLoggableCaller.Name(new string('r', 10_000)).Length);
    }

    [Fact]
    public void Roles_AreSanitizedSortedDistinctAndBounded()
    {
        Assert.Equal("none", RtLoggableCaller.Roles(null));
        Assert.Equal("A, B_x", RtLoggableCaller.Roles(["B\nx", "A", "A", " "]));
        Assert.EndsWith(", +5 more", RtLoggableCaller.Roles(Enumerable.Range(0, 25).Select(i => $"R{i:D2}")));
    }
}
