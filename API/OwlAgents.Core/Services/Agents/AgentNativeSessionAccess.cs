using OwlAgents.BaseTypes.Options;

namespace OwlAgents.Core.Services.Agents;

// Native provider stores have no tenant identity. Remote/API-key tenants must use the owned,
// generic session API; only the historical single-user host may browse/adopt native threads.
public static class AgentNativeSessionAccess
{
    public static bool IsAllowed(IAgentCallerContext caller, AgentRuntimeOptions options)
        => caller.OwnerUserId == SingleUserAgentCallerContext.DefaultOwner &&
           (caller.IsAuthenticated
               ? options.LocalOnly && caller.IsTrustedLocalClient
               : !options.LocalOnly);
}
