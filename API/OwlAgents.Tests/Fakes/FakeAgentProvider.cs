using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Tests.Fakes;

// Proveedor de agente de mentira: registra las llamadas recibidas y no lanza ningun proceso. Sirve
// para probar el enrutado por IAgentProviderRegistry sin CLIs instaladas.
public sealed class FakeAgentProvider : IAgentProvider
{
    public FakeAgentProvider(string key, AgentProviderCapabilities? capabilities = null,
        IReadOnlyList<string>? aliases = null, bool available = true)
    {
        Key = key;
        Aliases = aliases ?? [];
        Capabilities = capabilities ?? DefaultCapabilities();
        Available = available;
    }

    public string Key { get; }
    public IReadOnlyList<string> Aliases { get; }
    public AgentProviderCapabilities Capabilities { get; }
    public bool Available { get; set; }

    public List<StartSessionCommand> Starts { get; } = [];
    public List<SendMessageCommand> Sends { get; } = [];
    public List<StopSessionCommand> Stops { get; } = [];
    public List<CompactSessionCommand> Compactions { get; } = [];
    public List<TimeSpan> Sweeps { get; } = [];
    public List<ReconcileSessionItem> ActiveSessions { get; } = [];
    public Exception? StartThrows { get; set; }
    public Exception? SendThrows { get; set; }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(Available);

    public Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
    {
        Starts.Add(command);
        return StartThrows is null ? Task.CompletedTask : Task.FromException(StartThrows);
    }

    public Task SendMessageAsync(SendMessageCommand command, AgentSessionData session,
        CancellationToken ct = default)
    {
        Sends.Add(command);
        return SendThrows is null ? Task.CompletedTask : Task.FromException(SendThrows);
    }

    public Task StopSessionAsync(StopSessionCommand command, AgentSessionData session,
        CancellationToken ct = default)
    {
        Stops.Add(command);
        return Task.CompletedTask;
    }

    public Task CompactSessionAsync(CompactSessionCommand command, AgentSessionData session,
        CancellationToken ct = default)
    {
        Compactions.Add(command);
        return Task.CompletedTask;
    }

    public IReadOnlyList<ReconcileSessionItem> SnapshotActiveSessions() => ActiveSessions;

    public Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default)
    {
        Sweeps.Add(idleAfter);
        return Task.CompletedTask;
    }

    public static AgentProviderCapabilities DefaultCapabilities(bool supportsReconcile = true,
        bool supportsIdleSweep = true, bool supportsManualCompaction = true,
        IReadOnlyList<string>? thinkingLevels = null) => new()
    {
        SupportsResume = true,
        SupportsSteering = true,
        SupportsFileChanges = true,
        SupportsUsageReporting = false,
        SupportsImages = true,
        SupportsFollowUp = true,
        SupportsManualCompaction = supportsManualCompaction,
        SupportsSessionListing = false,
        SupportsReconcile = supportsReconcile,
        SupportsIdleSweep = supportsIdleSweep,
        ThinkingLevels = thinkingLevels ?? ["low", "medium", "high", "xhigh", "max"]
    };

    // Registro equivalente al de produccion (claude/codex/pi/grok) para pruebas que solo necesitan
    // que el proveedor exista y declare sus capacidades reales.
    public static AgentProviderRegistry BuildDefaultRegistry() => new(
    [
        new FakeAgentProvider("claude", DefaultCapabilities(
            thinkingLevels: ["low", "medium", "high", "xhigh", "max", "ultra", "ultracode"]),
            aliases: ["claude-code"]),
        new FakeAgentProvider("codex", DefaultCapabilities(supportsIdleSweep: false)),
        new FakeAgentProvider("pi", DefaultCapabilities(
            thinkingLevels: ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "ultracode"])),
        new FakeAgentProvider("grok", DefaultCapabilities(supportsManualCompaction: false))
    ]);
}
