using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.AgentRuntime;

namespace OwlAgents.Tests.Fakes;

/// <summary>
/// El runtime local visto por el Business: solo le pregunta que maquina es esta para poder resolver
/// el <c>MachineId</c> de un arranque que no lo trae. Los comandos no se ejecutan aqui; de eso se
/// encarga <c>IAgentCommandSender</c>, que en las pruebas ya tiene su propio doble.
/// </summary>
internal sealed class FakeLocalAgentRuntime(string machineId, bool enabled = true) : ILocalAgentRuntime
{
    public string MachineId { get; } = machineId;

    public bool Enabled { get; } = enabled;

    public bool IsOnline => Enabled;

    public Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task SendMessageAsync(SendMessageCommand command, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task StopSessionAsync(StopSessionCommand command, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task CompactSessionAsync(CompactSessionCommand command, CancellationToken ct = default)
        => Task.CompletedTask;

    public Task HeartbeatAsync(CancellationToken ct = default) => Task.CompletedTask;
}
