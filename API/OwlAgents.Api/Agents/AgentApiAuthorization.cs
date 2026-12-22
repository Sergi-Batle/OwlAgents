using System.Net;
using Microsoft.AspNetCore.Authorization;

namespace OwlAgents.Api.Agents;

/// <summary>
/// Preserve the local single-user experience without removing authentication from network callers.
/// Only true socket loopback peers may use the historical owner "owl" anonymously.
/// In particular, proxy-supplied IP headers and Host are never trusted for this decision.
/// </summary>
internal static class AgentApiAuthorization
{
    internal static bool IsAllowed(
        AuthorizationHandlerContext authorization,
        bool requireApiKey,
        bool allowAnonymousLoopback)
    {
        if (!requireApiKey || authorization.User.Identity?.IsAuthenticated == true)
            return true;

        if (!allowAnonymousLoopback || authorization.Resource is not HttpContext http)
            return false;

        // A supplied but invalid key must not silently fall back to the historical owner.
        // This also ensures the cloud MCP cannot lose tenant isolation on a typo in its key.
        if (http.Request.Headers.ContainsKey("Authorization") ||
            http.Request.Headers.ContainsKey(AgentApiKeyHandler.ApiKeyHeader))
            return false;

        return http.Connection.RemoteIpAddress is { } remote &&
               IPAddress.IsLoopback(remote);
    }
}
