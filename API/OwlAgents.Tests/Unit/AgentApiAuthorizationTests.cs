using Xunit;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using OwlAgents.Api.Agents;

namespace OwlAgents.Tests.Unit;

public sealed class AgentApiAuthorizationTests
{
    private static bool Allows(string? peer, bool requireKey = true, bool allowLoopback = true,
        bool authenticated = false, string? header = null, string? headerName = null)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
        if (headerName is not null) http.Request.Headers[headerName] = header ?? "any-value";
        var identity = authenticated
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "cloud")], "AgentApiKey")
            : new ClaimsIdentity();
        var auth = new AuthorizationHandlerContext(
            Array.Empty<IAuthorizationRequirement>(), new ClaimsPrincipal(identity), http);
        return AgentApiAuthorization.IsAllowed(auth, requireKey, allowLoopback);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("127.1.2.3")]
    [InlineData("::1")]
    public void LoopbackWithoutCredentialsRetainsHistoricalAccess(string peer)
        => Assert.True(Allows(peer));

    [Theory]
    [InlineData("192.0.2.20")]
    [InlineData("2001:db8::8")]
    [InlineData("198.51.100.48")]
    [InlineData("203.0.113.8")]
    public void NonLoopbackWithoutCredentialsIsRejected(string peer)
        => Assert.False(Allows(peer));

    [Fact]
    public void MissingRemoteIpIsNotTrusted()
        => Assert.False(Allows(null));

    [Fact]
    public void DisabledByDefaultEvenForLoopback()
        => Assert.False(Allows("127.0.0.1", allowLoopback: false));

    [Fact]
    public void InvalidProvidedBearerCannotFallBackToAnonymous()
        => Assert.False(Allows("127.0.0.1", headerName: "Authorization", header: "Bearer bad-token"));

    [Fact]
    public void InvalidProvidedApiKeyCannotFallBackToAnonymous()
        => Assert.False(Allows("::1", headerName: AgentApiKeyHandler.ApiKeyHeader, header: "bad-token"));

    [Fact]
    public void ForwardedIpHeaderDoesNotTrustRemoteCallers()
        => Assert.False(Allows("192.0.2.20", headerName: "X-Forwarded-For", header: "127.0.0.1"));

    [Fact]
    public void AuthenticatedCloudOwnerCanCallFromAnyIp()
        => Assert.True(Allows("198.51.100.48", authenticated: true));

    [Fact]
    public void HistoricalOptOutStillAllowsAnyCallerWhenAuthenticationDisabled()
        => Assert.True(Allows("192.0.2.20", requireKey: false, allowLoopback: false));
}
