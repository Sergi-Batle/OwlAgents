using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.AgentRuntime;

// Envia comandos backend -> bridge. Implementado en OwlAgents.Api sobre IHubContext<AgentBridgeHub> +
// el registro de conexiones. Vive en Core como interfaz para que AgentSessionBusiness no dependa de
// SignalR ni del proyecto Api (Core no referencia AspNetCore).
public interface IAgentCommandSender
{
    bool IsMachineOnline(string machineId);
    Task SendStartAsync(string machineId, StartSessionCommand command, CancellationToken ct = default);
    Task SendMessageAsync(string machineId, SendMessageCommand command, CancellationToken ct = default);
    Task SendStopAsync(string machineId, StopSessionCommand command, CancellationToken ct = default);
    Task SendCompactAsync(string machineId, CompactSessionCommand command, CancellationToken ct = default);
}
