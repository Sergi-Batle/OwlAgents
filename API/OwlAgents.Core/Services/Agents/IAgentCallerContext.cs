namespace OwlAgents.Core.Services.Agents;

// Quien esta llamando al motor de sesiones. Existe para que el Business no tenga que conocer HTTP:
// OwlAgents.Api lo resuelve desde la API key (owl.AgentApiClient) y OwlSite/in-process usa el default
// mono-usuario. Todas las sesiones se crean y se leen con este OwnerUserId.
public interface IAgentCallerContext
{
    string OwnerUserId { get; }
    // Cliente API concreto (null en el modo mono-usuario). Sirve para trazas y rate limit.
    string? ClientId { get; }
    bool IsAuthenticated { get; }
    // Set only by a trusted host adapter, never by request parameters or forwarding headers.
    bool IsTrustedLocalClient => false;
}

// Comportamiento historico: un unico usuario logico 'owl'. Es el default cuando no hay API keys.
public sealed class SingleUserAgentCallerContext : IAgentCallerContext
{
    public const string DefaultOwner = "owl";

    public string OwnerUserId => DefaultOwner;
    public string? ClientId => null;
    public bool IsAuthenticated => false;
}
