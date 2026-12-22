using Microsoft.AspNetCore.SignalR;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;

namespace OwlAgents.Api.Agents;

// Hub SignalR al que cada runtime de agentes (Windows Service en un PC) se conecta de forma SALIENTE. No hay
// auth middleware en OwlAgents.Api: la conexion se valida a mano en OnConnectedAsync contra el token de
// maquina (owl.AgentMachine.TokenHash). El bridge pasa ?machineId=..&access_token=.. (o Bearer).
//
// Metodos publicos = eventos bridge -> backend. Comandos backend -> bridge salen por
// AgentCommandSender (IHubContext). MachineId de Heartbeat/Reconcile se estampa desde la conexion
// autenticada para que un bridge no pueda hablar por otra maquina.
public sealed class AgentBridgeHub : Hub
{
    private readonly AgentSessionBusiness _business;
    private readonly IAgentBridgeRegistry _registry;
    private readonly ILogger<AgentBridgeHub> _logger;

    public AgentBridgeHub(AgentSessionBusiness business, IAgentBridgeRegistry registry, ILogger<AgentBridgeHub> logger)
    {
        _business = business;
        _registry = registry;
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        var http = Context.GetHttpContext();
        var machineId = http?.Request.Query["machineId"].ToString();
        var token = ExtractToken(http);

        if (string.IsNullOrWhiteSpace(machineId) ||
            !await _business.ValidateMachineTokenAsync(machineId, token, Context.ConnectionAborted))
        {
            _logger.LogWarning("Rechazada conexion de bridge: machineId='{Machine}' token invalido.", machineId);
            Context.Abort();
            return;
        }

        _registry.Add(machineId, Context.ConnectionId);
        await _business.SetMachinePresenceAsync(machineId, online: true, runtimeAvailable: false, Context.ConnectionAborted);
        _logger.LogInformation("Bridge conectado: {Machine} ({Conn}).", machineId, Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var machineId = _registry.GetMachineId(Context.ConnectionId);
        _registry.Remove(Context.ConnectionId);
        if (machineId is not null)
        {
            await _business.SetMachinePresenceAsync(machineId, online: false, runtimeAvailable: false);
            _logger.LogInformation("Bridge desconectado: {Machine}.", machineId);
        }
        await base.OnDisconnectedAsync(exception);
    }

    // ---- eventos bridge -> backend ----

    public Task SessionStarted(SessionStartedEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.OnSessionStartedAsync(e, Context.ConnectionAborted));
    public Task SessionStatusChanged(SessionStatusChangedEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.OnSessionStatusChangedAsync(e, Context.ConnectionAborted));
    public Task SessionOutput(SessionOutputEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.OnSessionOutputAsync(e, Context.ConnectionAborted));
    public Task SessionUsageChanged(SessionUsageChangedEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.PublishSessionUsageAsync(e, Context.ConnectionAborted));
    public Task SessionCompaction(SessionCompactionEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.PublishSessionCompactionAsync(e, Context.ConnectionAborted));
    public Task BridgeError(BridgeErrorEvent e) => ForOwnedSessionAsync(e.InternalSessionId,
        () => _business.OnBridgeErrorAsync(e, Context.ConnectionAborted));

    public Task ReconcileSessions(ReconcileSessionsEvent e)
    {
        e.MachineId = RequireMachineId();       // no confiar en el MachineId del payload
        return _business.OnReconcileAsync(e, Context.ConnectionAborted);
    }

    public Task Heartbeat(HeartbeatEvent e)
    {
        e.MachineId = RequireMachineId();
        return _business.OnHeartbeatAsync(e, Context.ConnectionAborted);
    }

    private string RequireMachineId()
        => _registry.GetMachineId(Context.ConnectionId)
           ?? throw new HubException("Conexion no asociada a ninguna maquina.");

    private async Task ForOwnedSessionAsync(string? internalSessionId, Func<Task> handler)
    {
        await _business.EnsureSessionMachineAsync(internalSessionId, RequireMachineId(),
            Context.ConnectionAborted);
        await handler();
    }

    private static string? ExtractToken(HttpContext? http)
    {
        if (http is null) return null;
        var fromQuery = http.Request.Query["access_token"].ToString();
        if (!string.IsNullOrWhiteSpace(fromQuery)) return fromQuery;

        var auth = http.Request.Headers.Authorization.ToString();
        return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth["Bearer ".Length..].Trim() : null;
    }
}
