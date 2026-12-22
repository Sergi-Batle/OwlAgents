using System.Security.Claims;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Visual metadata never inherits the generic agents legacy anonymous/loopback owner fallback.
// Claims must come together from one authenticated identity, not from request selectors/body.
internal static class VisualMetadataAccess
{
    internal static bool HasIdentity(ClaimsPrincipal principal) => Identity(principal, out _, out _);

    internal static bool Matches(HttpContext http, IAgentCallerContext? caller, string owner)
        => (http.Features.Get<IVisualApiKeyLease>()?.IsCurrent ?? true) &&
            caller is { IsAuthenticated: true } && Identity(http.User, out var authenticatedOwner, out var client) &&
            caller.OwnerUserId == authenticatedOwner && owner == authenticatedOwner && caller.ClientId == client;

    private static bool Identity(ClaimsPrincipal principal, out string owner, out string client)
    {
        owner = client = "";
        var identities = principal.Identities.Where(i => i.IsAuthenticated).ToArray();
        if (identities.Length != 1) return false;
        var owners = identities[0].FindAll(AgentApiKeyHandler.OwnerClaim).ToArray();
        var clients = identities[0].FindAll(AgentApiKeyHandler.ClientIdClaim).ToArray();
        if (owners.Length != 1 || clients.Length != 1 || !Valid(owners[0].Value) || !Valid(clients[0].Value)) return false;
        owner = owners[0].Value; client = clients[0].Value; return true;
    }

    private static bool Valid(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 256 && !value.Any(char.IsControl);
}
