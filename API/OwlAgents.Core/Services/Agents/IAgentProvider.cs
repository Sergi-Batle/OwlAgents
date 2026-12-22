using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Contrato unico de los proveedores de agente (claude/codex/pi/grok). Sustituye a las cuatro
// interfaces por manager: el runtime y el Business hablan con IAgentProvider y nunca con un manager
// concreto, asi que anadir un proveedor = registrar una clase mas en DI.
//
// Modelos de proceso admitidos: un proceso por sesion (claude/pi/grok) y un proceso compartido por
// todas las sesiones (codex app-server). Lo que no encaja en ambos se declara en Capabilities.
public interface IAgentProvider
{
    // Clave canonica del proveedor; coincide con owl.AgentProviderType.ProviderKey.
    string Key { get; }

    // Claves adicionales aceptadas de clientes o configuraciones antiguas (p.ej. "claude-code").
    IReadOnlyList<string> Aliases { get; }

    AgentProviderCapabilities Capabilities { get; }

    // CLI disponible en el host (resolucion cacheada; la usa el heartbeat para la presencia).
    Task<bool> IsAvailableAsync(CancellationToken ct = default);

    Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default);

    Task SendMessageAsync(SendMessageCommand command, AgentSessionData session,
        CancellationToken ct = default);

    Task CompactSessionAsync(CompactSessionCommand command, AgentSessionData session,
        CancellationToken ct = default);

    Task StopSessionAsync(StopSessionCommand command, AgentSessionData session,
        CancellationToken ct = default);

    // Sesiones vivas en memoria para la reconciliacion del heartbeat. Vacio si el proveedor no
    // mantiene estado por sesion (Capabilities.SupportsReconcile = false).
    IReadOnlyList<ReconcileSessionItem> SnapshotActiveSessions();

    // Libera procesos sin turno activo pasados idleAfter. No-op si SupportsIdleSweep = false.
    Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default);
}

// Descriptor declarativo de lo que soporta cada proveedor. Sustituye a las reglas cableadas en
// AgentSessionBusiness (p.ej. "grok no soporta plan") y a las listas estaticas de thinking repartidas
// por los managers. Se expone tal cual a los clientes para que dejen de llevar reglas propias.
public sealed record AgentProviderCapabilities
{
    // Puede reabrir una sesion existente por su ExternalSessionId (resume/continue/load/thread).
    public required bool SupportsResume { get; init; }

    // Admite mensaje durante un turno activo (steering). Si no, el mensaje espera al turno siguiente.
    public required bool SupportsSteering { get; init; }

    // Publica cambios de fichero normalizados (Stream='files').
    public required bool SupportsFileChanges { get; init; }

    // El CLI reporta tokens/coste por turno o sesion (aun no persistido por OwlCore).
    public required bool SupportsUsageReporting { get; init; }

    // Puede recibir bloques de imagen y conservarlos al resume.
    public required bool SupportsImages { get; init; }

    // Puede recibir follow-up persistido al terminar turno.
    public required bool SupportsFollowUp { get; init; }

    // Expone compactacion manual nativa.
    public required bool SupportsManualCompaction { get; init; }

    // Puede listar sesiones nativas del host ademas de las creadas por OwlCore (codex thread/list).
    public required bool SupportsSessionListing { get; init; }

    // Mantiene estado por sesion utilizable en la reconciliacion del heartbeat.
    public required bool SupportsReconcile { get; init; }

    // El proceso se puede liberar por inactividad y resucitar en el siguiente send.
    public required bool SupportsIdleSweep { get; init; }

    // Ids de thinking aceptados por el proveedor, incluidos los alias historicos que degrada.
    // Fallback cuando owl.LlmType.ThinkingOptions esta vacio (la lista por MODELO manda).
    public required IReadOnlyList<string> ThinkingLevels { get; init; }

    // Nota corta sobre el mapeo real al CLI (colapsos, alias); informativa para los clientes.
    public string? ThinkingNote { get; init; }
}
