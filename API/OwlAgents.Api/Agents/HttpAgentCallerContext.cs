using System.Net;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Resuelve el propietario de la llamada desde la API key autenticada (AgentApiKeyHandler). Sin
// credencial cae al propietario historico 'owl', que es lo que mantiene funcionando a OwlDesktop y
// OwlMobile mientras Agents:RequireApiKey siga en false.
public sealed class HttpAgentCallerContext : IAgentCallerContext
{
    private readonly IHttpContextAccessor _accessor;

    private readonly AgentRuntimeOptions _options;

    public HttpAgentCallerContext(IHttpContextAccessor accessor, IOptions<AgentRuntimeOptions> options)
    {
        _accessor = accessor;
        _options = options.Value;
    }

    public string OwnerUserId
        => _accessor.HttpContext?.User.FindFirst(AgentApiKeyHandler.OwnerClaim)?.Value is { Length: > 0 } owner
            ? owner
            : SingleUserAgentCallerContext.DefaultOwner;

    public string? ClientId
        => _accessor.HttpContext?.User.FindFirst(AgentApiKeyHandler.ClientIdClaim)?.Value;

    public bool IsAuthenticated => _accessor.HttpContext?.User.Identity?.IsAuthenticated == true && ClientId is not null;

    public bool IsTrustedLocalClient
        => _options.LocalOnly && IsAuthenticated && ClientId == "macos-local" &&
           OwnerUserId == SingleUserAgentCallerContext.DefaultOwner &&
           _accessor.HttpContext?.Connection.RemoteIpAddress is { } peer && IPAddress.IsLoopback(peer);
}
