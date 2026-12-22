using Microsoft.AspNetCore.SignalR;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.AgentRuntime;

namespace OwlAgents.Api.Agents;

// Implementacion de IAgentCommandSender (Core) sobre SignalR. En la maquina LOCAL (misma que la API)
// todos los providers se despachan al bridge local in-process (managers directos claude/codex/pi);
// el hub queda para maquinas remotas futuras: los nombres de metodo ("StartSession"...) los escucha
// el HubConnection del bridge remoto en ese PC.
public sealed class AgentCommandSender : IAgentCommandSender
{
    private readonly bool _localOnly;
    private readonly IHubContext<AgentBridgeHub> _hub;
    private readonly IAgentBridgeRegistry _registry;
    private readonly ILocalAgentRuntime _local;
    private readonly ILogger<AgentCommandSender> _logger;
    private readonly CancellationToken _applicationStopping;

    public AgentCommandSender(IHubContext<AgentBridgeHub> hub, IAgentBridgeRegistry registry, ILocalAgentRuntime local,
        ILogger<AgentCommandSender> logger, IHostApplicationLifetime lifetime, Microsoft.Extensions.Options.IOptions<OwlAgents.BaseTypes.Options.AgentRuntimeOptions>? options = null)
    {
        _hub = hub;
        _registry = registry;
        _local = local;
        _logger = logger;
        _applicationStopping = lifetime.ApplicationStopping;
        _localOnly = options?.Value.LocalOnly ?? false;
    }

    public bool IsMachineOnline(string machineId)
        => IsLocal(machineId) || (!_localOnly && _registry.IsOnline(machineId));

    public Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default)
        => Route(machineId, "StartSession", command, token => _local.StartSessionAsync(command, token), ct);

    public Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default)
        => Route(machineId, "SendMessage", command, token => _local.SendMessageAsync(command, token), ct);

    public Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default)
        => Route(machineId, "StopSession", command, token => _local.StopSessionAsync(command, token), ct);

    public Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default)
        => Route(machineId, "CompactSession", command, token => _local.CompactSessionAsync(command, token), ct);

    private bool IsLocal(string machineId)
        => _local.IsOnline && string.Equals(machineId, _local.MachineId, StringComparison.OrdinalIgnoreCase);

    // La maquina local SIEMPRE despacha en local (los managers directos viven en la API); el hub solo
    // aplica a maquinas remotas. El dispatch local va en background: arrancar un CLI tarda segundos y
    // el POST no debe bloquearse esperando.
    private Task Route(string machineId, string method, object payload,
        Func<CancellationToken, Task> localDispatch, CancellationToken ct)
    {
        if (!IsLocal(machineId))
        {
            if (!_localOnly && _registry.IsOnline(machineId)) return SendAsync(machineId, method, payload, ct);
            throw new InvalidOperationException($"La maquina '{machineId}' no esta conectada.");
        }
        _ = Task.Run(async () =>
        {
            try
            {
                // El POST ya ha respondido cuando arranca el manager. RequestAborted se cancela al
                // cerrar esa petición y no puede gobernar trabajo fire-and-forget; el runtime local
                // sólo se cancela cuando se detiene el host.
                await localDispatch(_applicationStopping);
            }
            catch (Exception ex)
            {
                // Sin esto la excepcion se pierde y la sesion queda en Queued sin traza.
                _logger.LogError(ex, "Fallo el dispatch local {Method} en '{MachineId}'", method, machineId);
            }
        }, CancellationToken.None);
        return Task.CompletedTask;
    }

    private Task SendAsync(string machineId, string method, object payload, CancellationToken ct)
    {
        var connectionId = _registry.GetConnectionId(machineId)
            ?? throw new InvalidOperationException($"La maquina '{machineId}' no esta conectada.");
        return _hub.Clients.Client(connectionId).SendAsync(method, payload, ct);
    }
}
