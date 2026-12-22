using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.AgentRuntime;

// Bridge local in-process: enruta cada comando de sesion al manager directo de su provider
// (claude/codex/pi/grok); el daemon/runtime anterior ya no existe. Cubre la maquina local; las maquinas
// remotas siguen entrando por el hub SignalR (bridges remotos futuros).
public interface ILocalAgentRuntime
{
    string MachineId { get; }
    bool Enabled { get; }
    // Presencia cacheada: al menos un CLI de agente (claude/codex/pi/grok) disponible en el host.
    bool IsOnline { get; }
    Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default);
    Task SendMessageAsync(SendMessageCommand command, CancellationToken ct = default);
    Task StopSessionAsync(StopSessionCommand command, CancellationToken ct = default);
    Task CompactSessionAsync(CompactSessionCommand command, CancellationToken ct = default);
    // Ciclo del worker: registra la maquina si falta, actualiza presencia, reconcilia sesiones desde
    // el estado in-memory de los managers y libera procesos idle.
    Task HeartbeatAsync(CancellationToken ct = default);
}

public sealed class LocalAgentRuntime : ILocalAgentRuntime
{
    private readonly IAgentProviderRegistry _providers;
    private readonly IServiceScopeFactory _scopes;
    private readonly BaseTypes.Options.AgentRuntimeOptions _options;
    private readonly ILogger<LocalAgentRuntime> _logger;
    private readonly ConcurrentDictionary<string, byte> _completedMessageCommands = new(StringComparer.Ordinal);
    private readonly string _machineId;
    private readonly DateTime _startedAtUtc = DateTime.UtcNow;
    private volatile bool _isOnline;
    private bool _registered;
    private bool _startupReconciled;

    public LocalAgentRuntime(IAgentProviderRegistry providers, IServiceScopeFactory scopes,
        IOptions<BaseTypes.Options.AgentRuntimeOptions> options, ILogger<LocalAgentRuntime> logger)
    {
        _providers = providers;
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
        _machineId = string.IsNullOrWhiteSpace(_options.LocalMachineId)
            ? Environment.MachineName : _options.LocalMachineId!.Trim();
    }

    public string MachineId => _machineId;
    public bool Enabled => _options.LocalRuntimeEnabled;
    public bool IsOnline => Enabled && _isOnline;

    // ============================ comandos ============================

    public async Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
    {
        var provider = _providers.Find(command.Provider);
        if (provider is null)
        {
            await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.ProviderNotSupported,
                $"Provider '{command.Provider}' sin integracion directa.", ct);
            return;
        }

        try { await provider.StartSessionAsync(command, ct); }
        catch (Exception ex)
        {
            await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.StartFailed(provider.Key),
                ex.Message, ct);
        }
    }

    public async Task SendMessageAsync(SendMessageCommand command, CancellationToken ct = default)
    {
        var commandKey = $"{command.InternalSessionId}:{command.IdempotencyKey}";
        if (!_completedMessageCommands.TryAdd(commandKey, 0)) return;

        var completed = false;
        try
        {
            var session = await ResolveSessionAsync(command.InternalSessionId, ct);
            if (session is null)
            {
                await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.NoAgent,
                    "La sesion no existe.", ct);
                return;
            }

            try
            {
                await _providers.Resolve(session.Provider).SendMessageAsync(command, session, ct);
                completed = true;
            }
            catch (AgentException ex)
            {
                await ReportErrorAsync(command.InternalSessionId, ex.Code, ex.Message, ct);
            }
            catch (Exception ex)
            {
                await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.SendFailed, ex.Message, ct);
            }
        }
        finally
        {
            if (!completed) _completedMessageCommands.TryRemove(commandKey, out _);
        }
    }

    public async Task StopSessionAsync(StopSessionCommand command, CancellationToken ct = default)
    {
        var session = await ResolveSessionAsync(command.InternalSessionId, ct);
        if (session is null) return;

        try
        {
            var provider = _providers.Find(session.Provider);
            if (provider is not null) await provider.StopSessionAsync(command, session, ct);
        }
        catch (AgentException ex)
        {
            await ReportErrorAsync(command.InternalSessionId, ex.Code, ex.Message, ct);
        }
        catch (Exception ex)
        {
            await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.StopFailed, ex.Message, ct);
        }
        CleanupMessageCommands(command.InternalSessionId);
    }

    public async Task CompactSessionAsync(CompactSessionCommand command, CancellationToken ct = default)
    {
        var session = await ResolveSessionAsync(command.InternalSessionId, ct);
        if (session is null) return;
        try { await _providers.Resolve(session.Provider).CompactSessionAsync(command, session, ct); }
        catch (Exception ex) { await ReportErrorAsync(command.InternalSessionId, AgentErrorCodes.SendFailed, ex.Message, ct); }
    }

    // ============================ heartbeat ============================

    public async Task HeartbeatAsync(CancellationToken ct = default)
    {
        if (!Enabled) return;

        var available = false;
        foreach (var provider in _providers.Providers)
            available |= await provider.IsAvailableAsync(ct);
        _isOnline = available;

        using var scope = _scopes.CreateScope();
        var business = scope.ServiceProvider.GetRequiredService<AgentSessionBusiness>();

        if (!_registered)
        {
            await EnsureRegisteredAsync(scope.ServiceProvider, ct);
            _registered = true;
        }

        // runtimeAvailable = "algun CLI de agente disponible" (los clientes solo lo muestran).
        await business.SetMachinePresenceAsync(MachineId, online: _isOnline, runtimeAvailable: _isOnline, ct);

        // Reconciliacion in-memory: cada proveedor que mantiene estado por sesion reporta lo que tiene vivo.
        var items = _providers.Providers
            .Where(provider => provider.Capabilities.SupportsReconcile)
            .SelectMany(provider => provider.SnapshotActiveSessions())
            .ToList();

        // Primera pasada tras el arranque: las sesiones que quedaron Starting/Running en DB perdieron
        // su proceso con el reinicio de la API. "idle" => Idle (sin push FCM), que refleja
        // el contrato real: esperan input y un send las resucita via resume. Solo sesiones creadas
        // ANTES del arranque (las nuevas pueden estar arrancando legitimamente).
        if (!_startupReconciled)
        {
            _startupReconciled = true;
            var live = items.Select(item => item.InternalSessionId).OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            items.AddRange(await ListOrphanedSessionsAsync(scope.ServiceProvider, live, ct));
        }

        if (items.Count > 0)
            await business.OnReconcileAsync(new ReconcileSessionsEvent
            {
                MachineId = MachineId,
                RuntimeAvailable = _isOnline,
                Sessions = items,
                Ts = DateTime.UtcNow
            }, ct);

        // Sweep de procesos idle aprovechando la cadencia del worker (sin timers nuevos).
        var idleAfter = TimeSpan.FromMinutes(Math.Max(1, _options.AgentIdleMinutes));
        foreach (var provider in _providers.Providers)
            if (provider.Capabilities.SupportsIdleSweep)
                await provider.SweepIdleAsync(idleAfter, ct);
    }

    private async Task<List<ReconcileSessionItem>> ListOrphanedSessionsAsync(IServiceProvider services,
        HashSet<string> liveSessionIds, CancellationToken ct)
    {
        var factory = services.GetRequiredService<IAgentDbConnectionFactory>();
        var sessions = services.GetRequiredService<AgentSessionDatabase>();
        await using var conn = await factory.OpenAsync(ct);
        // Sin filtro de propietario: la reconciliacion es de la MAQUINA, no de un consumidor.
        var active = await sessions.ListAsync(conn, ownerUserId: null, MachineId,
            includeCompleted: false, ct);
        return active
            .Where(s => s.Status is SessionStatus.Starting or SessionStatus.Running &&
                        s.CreatedAt < _startedAtUtc &&
                        !liveSessionIds.Contains(s.InternalSessionId))
            .Select(s => new ReconcileSessionItem
            {
                InternalSessionId = s.InternalSessionId,
                ExternalSessionId = s.ExternalSessionId ?? "",
                Status = "idle"
            })
            .ToList();
    }

    // Alta idempotente de la maquina local en owl.AgentMachine. El TokenHash es aleatorio: el bridge
    // local no pasa por el hub, asi que el token nunca se usa (y no se pisa uno existente).
    private async Task EnsureRegisteredAsync(IServiceProvider services, CancellationToken ct)
    {
        var factory = services.GetRequiredService<IAgentDbConnectionFactory>();
        var machines = services.GetRequiredService<MachineDatabase>();
        await using var conn = await factory.OpenAsync(ct);
        if (await machines.GetTokenHashAsync(conn, MachineId, ct) is not null) return;

        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var randomHash = Convert.ToHexStringLower(SHA256.HashData(Guid.NewGuid().ToByteArray()));
            await machines.UpsertAsync(conn, tx, MachineId, AgentSessionBusiness.DefaultOwner,
                $"{MachineId} (local)", randomHash, ct);
            await tx.CommitAsync(ct);
            _logger.LogInformation("Bridge local: maquina '{Machine}' registrada.", MachineId);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }

    // ============================ helpers ============================

    private void CleanupMessageCommands(string internalSessionId)
    {
        foreach (var key in _completedMessageCommands.Keys
                     .Where(key => key.StartsWith(internalSessionId + ":", StringComparison.Ordinal)))
            _completedMessageCommands.TryRemove(key, out _);
    }

    private async Task<BaseTypes.Entities.Agents.AgentSessionData?> ResolveSessionAsync(
        string internalSessionId, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IAgentDbConnectionFactory>();
        var sessions = scope.ServiceProvider.GetRequiredService<AgentSessionDatabase>();
        await using var conn = await factory.OpenAsync(ct);
        return await sessions.GetByInternalIdAsync(conn, internalSessionId, ct);
    }

    private async Task ReportErrorAsync(string internalSessionId, string code, string message, CancellationToken ct)
    {
        _logger.LogWarning("Bridge local {Code} sesion={Session}: {Message}", code, internalSessionId, Truncate(message));
        using var scope = _scopes.CreateScope();
        var business = scope.ServiceProvider.GetRequiredService<AgentSessionBusiness>();
        await business.OnBridgeErrorAsync(new BridgeErrorEvent
        {
            InternalSessionId = internalSessionId,
            Code = code,
            Message = Truncate(message),
            Retryable = false,
            Ts = DateTime.UtcNow
        }, ct);
    }

    private static string Truncate(string value)
        => value.Length <= 500 ? value.Trim() : value[..500].Trim() + "...";
}
