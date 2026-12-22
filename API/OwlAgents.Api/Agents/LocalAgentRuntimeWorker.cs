using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.AgentRuntime;

namespace OwlAgents.Api.Agents;

// Worker del bridge local: cada LocalHeartbeatSeconds registra/actualiza presencia de la maquina
// local, reconcilia sesiones desde el estado in-memory de los managers directos y libera procesos
// de agente idle. Sin este worker la maquina local nunca aparece online y no se pueden crear sesiones.
public sealed class LocalAgentRuntimeWorker : BackgroundService
{
    private readonly ILocalAgentRuntime _bridge;
    private readonly AgentRuntimeOptions _options;
    private readonly ILogger<LocalAgentRuntimeWorker> _logger;

    public LocalAgentRuntimeWorker(ILocalAgentRuntime bridge, IOptions<AgentRuntimeOptions> options,
        ILogger<LocalAgentRuntimeWorker> logger)
    {
        _bridge = bridge;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_bridge.Enabled)
        {
            _logger.LogInformation("Runtime local de agentes deshabilitado (Agents:LocalRuntimeEnabled=false).");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(10, _options.LocalHeartbeatSeconds));
        // Primer latido en cuanto la API termina de arrancar (pequeño margen para la DB).
        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _bridge.HeartbeatAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Heartbeat del bridge local fallo; se reintenta en {Interval}.", interval);
            }
            await Task.Delay(interval, stoppingToken);
        }
    }
}
