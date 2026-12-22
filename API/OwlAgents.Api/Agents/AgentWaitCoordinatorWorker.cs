using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Api.Agents;

// Worker de las esperas durables: evalua por lotes las esperas abiertas aunque ningun cliente este
// conectado, para que una pregunta o un fin de turno ocurridos mientras ChatGPT/Grok estaban fuera
// queden como eventos recuperables. Solo observa; nunca para ni relanza sesiones. Sin la migracion 117
// se aparta con un unico aviso y vuelve a probar cada pocos minutos, sin afectar al resto de la API.
public sealed class AgentWaitCoordinatorWorker : BackgroundService
{
    private static readonly TimeSpan MissingTableBackoff = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxIdleDelay = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopes;
    private readonly AgentRuntimeOptions _options;
    private readonly ILogger<AgentWaitCoordinatorWorker> _logger;

    public AgentWaitCoordinatorWorker(IServiceScopeFactory scopes, IOptions<AgentRuntimeOptions> options,
        ILogger<AgentWaitCoordinatorWorker> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.WaitCoordinatorEnabled)
        {
            _logger.LogInformation("Coordinador de esperas durables deshabilitado (Agents:WaitCoordinatorEnabled=false).");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Clamp(_options.WaitCoordinatorIntervalSeconds, 1, 300));
        var idleDelay = TimeSpan.FromTicks(Math.Min(interval.Ticks * 4, Math.Max(interval.Ticks, MaxIdleDelay.Ticks)));
        var warnedMissingTable = false;
        var failures = 0;
        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = interval;
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var coordinator = scope.ServiceProvider.GetRequiredService<AgentWaitCoordinator>();
                var evaluated = await coordinator.SweepAsync(stoppingToken);
                if (evaluated == 0) delay = idleDelay;
                warnedMissingTable = false;
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) when (AgentWaitCoordinator.IsMissingTable(ex))
            {
                if (!warnedMissingTable)
                    _logger.LogWarning("owl.AgentWait no existe: aplica la migracion 117 para activar las esperas durables.");
                warnedMissingTable = true;
                delay = MissingTableBackoff;
            }
            catch (Exception ex)
            {
                failures++;
                delay = TimeSpan.FromTicks(Math.Min(interval.Ticks * (1L << Math.Min(failures, 6)), MissingTableBackoff.Ticks));
                _logger.LogWarning(ex, "Vuelta del coordinador de esperas fallida; se reintenta en {Delay}.", delay);
            }

            try { await Task.Delay(delay, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }
}
