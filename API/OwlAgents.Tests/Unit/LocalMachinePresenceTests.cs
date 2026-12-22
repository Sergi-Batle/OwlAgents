using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using Xunit;

namespace OwlAgents.Tests.Unit;

/// <summary>
/// Regresion del smoke Mac: la fila de macos-local quedaba en IsOnline=1 de la ejecucion anterior,
/// la lista de maquinas la daba por conectada y el arranque sin machineId respondia 400
/// "La maquina 'macos-local' no esta conectada" porque el runtime aun no habia latido.
/// </summary>
public sealed class LocalMachinePresenceTests
{
    [Fact]
    public void StaleOnlineRow_IsReportedOfflineUntilLocalRuntimeBeats()
    {
        var runtime = new PresenceRuntime("macos-local") { Online = false };
        var machines = new List<MachineData>
        {
            new() { MachineId = "macos-local", IsOnline = true, RuntimeAvailable = true },
            new() { MachineId = "PC-remoto", IsOnline = true, RuntimeAvailable = true },
        };

        var result = AgentSessionBusiness.ApplyLocalPresence(machines, runtime);

        Assert.False(result.Single(m => m.MachineId == "macos-local").IsOnline);
        Assert.False(result.Single(m => m.MachineId == "macos-local").RuntimeAvailable);
        Assert.True(result.Single(m => m.MachineId == "PC-remoto").IsOnline);

        runtime.Online = true;
        machines[0].RuntimeAvailable = true;
        result = AgentSessionBusiness.ApplyLocalPresence(machines, runtime);
        Assert.True(result.Single(m => m.MachineId == "macos-local").IsOnline);
        Assert.True(result.Single(m => m.MachineId == "macos-local").RuntimeAvailable);
    }

    [Fact]
    public void DisabledRuntime_KeepsStoredPresence()
    {
        var runtime = new PresenceRuntime("macos-local", enabled: false);
        var machines = new List<MachineData> { new() { MachineId = "macos-local", IsOnline = true, RuntimeAvailable = true } };

        Assert.True(AgentSessionBusiness.ApplyLocalPresence(machines, runtime).Single().IsOnline);
    }

    private sealed class PresenceRuntime(string machineId, bool enabled = true) : ILocalAgentRuntime
    {
        public bool Online { get; set; }
        public string MachineId { get; } = machineId;
        public bool Enabled { get; } = enabled;
        public bool IsOnline => Enabled && Online;
        public Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task SendMessageAsync(SendMessageCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopSessionAsync(StopSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task CompactSessionAsync(CompactSessionCommand command, CancellationToken ct = default) => Task.CompletedTask;
        public Task HeartbeatAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
