using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Protocolo backend <-> runtime de agentes (SignalR). El runtime inicia la conexion (saliente) al
// hub /hubs/agent-bridge. Comandos backend->bridge se envian con IHubContext.SendAsync(<metodo>).
// Eventos bridge->backend son metodos de hub que el bridge invoca. InternalSessionId = clave backend;
// ExternalSessionId = thread/session-dir nativo del provider (null hasta SessionStarted).

// ===================== backend -> bridge (comandos) =====================

[DataContract]
public sealed class StartSessionCommand
{
    [DataMember(Order = 1)] public string CorrelationId { get; set; } = "";
    [DataMember(Order = 2)] public string IdempotencyKey { get; set; } = "";
    [DataMember(Order = 3)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 4)] public string MachineId { get; set; } = "";
    [DataMember(Order = 5)] public string Provider { get; set; } = "";
    [DataMember(Order = 6)] public string Repo { get; set; } = "";
    [DataMember(Order = 7)] public string? Worktree { get; set; }
    [DataMember(Order = 8)] public string Prompt { get; set; } = "";
    // Modelo LLM (id ejecutable: claude --model / codex thread.model / pi --model) y titulo deseado.
    [DataMember(Order = 9)] public string? Model { get; set; }
    [DataMember(Order = 10)] public string? Title { get; set; }
    // Nivel de thinking; cada manager lo mapea a su CLI (claude --effort / pi set_thinking_level /
    // codex turn.effort). Null = default del provider.
    [DataMember(Order = 11)] public string? Thinking { get; set; }
    // Prompt se conserva por bridge legacy; Input es fuente rica normalizada.
    [DataMember(Order = 12)] public List<AgentInputItemData> Input { get; set; } = [];
}

[DataContract]
public sealed class SendMessageCommand
{
    [DataMember(Order = 1)] public string CorrelationId { get; set; } = "";
    [DataMember(Order = 2)] public string IdempotencyKey { get; set; } = "";
    [DataMember(Order = 3)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 4)] public string Message { get; set; } = "";
    [DataMember(Order = 5)] public string Kind { get; set; } = "turn";
    [DataMember(Order = 6)] public List<AgentInputItemData> Input { get; set; } = [];
}

[DataContract]
public sealed class CompactSessionCommand
{
    [DataMember(Order = 1)] public string CorrelationId { get; set; } = "";
    [DataMember(Order = 2)] public string IdempotencyKey { get; set; } = "";
    [DataMember(Order = 3)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 4)] public string OperationId { get; set; } = "";
}

[DataContract]
public sealed class StopSessionCommand
{
    [DataMember(Order = 1)] public string CorrelationId { get; set; } = "";
    [DataMember(Order = 2)] public string IdempotencyKey { get; set; } = "";
    [DataMember(Order = 3)] public string InternalSessionId { get; set; } = "";
}

// ===================== bridge -> backend (eventos) =====================

[DataContract]
public sealed class SessionStartedEvent
{
    [DataMember(Order = 1)] public string? CorrelationId { get; set; }
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string ExternalSessionId { get; set; } = "";
    [DataMember(Order = 4)] public string? Provider { get; set; }
    [DataMember(Order = 5)] public DateTime StartedAt { get; set; }
}

[DataContract]
public sealed class SessionStatusChangedEvent
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? ExternalSessionId { get; set; }
    // Estado en crudo del runtime; el backend lo mapea a SessionStatus.
    [DataMember(Order = 3)] public string Status { get; set; } = "";
    [DataMember(Order = 4)] public string? Reason { get; set; }
    [DataMember(Order = 5)] public DateTime Ts { get; set; }
}

[DataContract]
public sealed class SessionOutputEvent
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? ExternalSessionId { get; set; }
    [DataMember(Order = 3)] public long Seq { get; set; }
    [DataMember(Order = 4)] public string Stream { get; set; } = "agent";
    [DataMember(Order = 5)] public string Chunk { get; set; } = "";
    [DataMember(Order = 6)] public DateTime Ts { get; set; }
    // Clave idempotente opcional del productor. Bridges antiguos no la envian: OwlCore mantiene
    // compatibilidad derivandola de Seq. Managers locales: codex:{thread}:{item},
    // claude:{session}:{msg}:{bloque}, pi:{sesion}:{timestamp}:{hash},
    // o streaming: {provider}:{session}:{messageId}:p{n}|:final.
    [DataMember(Order = 7)] public string? SourceEventId { get; set; }
    // Agrupa filas append-only de un mensaje logico (part + final/rewrite). Null = fila monolitica.
    [DataMember(Order = 8)] public string? MessageId { get; set; }
    // part | final | rewrite. Default final (filas legacy / sellado simple).
    [DataMember(Order = 9)] public string Phase { get; set; } = "final";
    [DataMember(Order = 10)] public string? Title { get; set; }
    [DataMember(Order = 11)] public string? Detail { get; set; }
}

[DataContract]
public sealed class SessionUsageChangedEvent
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? ProviderTurnId { get; set; }
    [DataMember(Order = 3)] public string Kind { get; set; } = "turn";
    [DataMember(Order = 4)] public long? InputTokens { get; set; }
    [DataMember(Order = 5)] public long? OutputTokens { get; set; }
    [DataMember(Order = 6)] public long? CacheReadTokens { get; set; }
    [DataMember(Order = 7)] public long? CacheWriteTokens { get; set; }
    [DataMember(Order = 8)] public long? ContextUsedTokens { get; set; }
    [DataMember(Order = 9)] public long? ContextWindowTokens { get; set; }
    [DataMember(Order = 10)] public decimal? CostUsd { get; set; }
    [DataMember(Order = 11)] public string? Purpose { get; set; }
    [DataMember(Order = 12)] public DateTime Ts { get; set; }
    [DataMember(Order = 13)] public string CounterKind { get; set; } = "delta";
    [DataMember(Order = 14)] public string? Source { get; set; }
    [DataMember(Order = 15)] public DateTime? ObservedAt { get; set; }
    [DataMember(Order = 16)] public string? EventId { get; set; }
    [DataMember(Order = 17)] public long? TotalTokens { get; set; }
    [DataMember(Order = 18)] public decimal? ContextPercent { get; set; }
    [DataMember(Order = 19)] public string? ContextKind { get; set; }
    [DataMember(Order = 20)] public string? CostCounterKind { get; set; }
}

[DataContract]
public sealed class SessionCompactionEvent
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string OperationId { get; set; } = "";
    [DataMember(Order = 3)] public string Status { get; set; } = "completed";
    [DataMember(Order = 4)] public string? Reason { get; set; }
    [DataMember(Order = 5)] public DateTime Ts { get; set; }
}

[DataContract]
public sealed class ReconcileSessionItem
{
    [DataMember(Order = 1)] public string ExternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? InternalSessionId { get; set; }
    [DataMember(Order = 3)] public string Status { get; set; } = "";
    [DataMember(Order = 4)] public string? Provider { get; set; }
    [DataMember(Order = 5)] public string? Cwd { get; set; }
}

[DataContract]
public sealed class ReconcileSessionsEvent
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public bool RuntimeAvailable { get; set; }
    [DataMember(Order = 3)] public List<ReconcileSessionItem> Sessions { get; set; } = [];
    [DataMember(Order = 4)] public DateTime Ts { get; set; }
}

[DataContract]
public sealed class HeartbeatEvent
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public bool RuntimeAvailable { get; set; }
    [DataMember(Order = 3)] public int ActiveSessions { get; set; }
    [DataMember(Order = 4)] public DateTime Ts { get; set; }
}

[DataContract]
public sealed class BridgeErrorEvent
{
    [DataMember(Order = 1)] public string? CorrelationId { get; set; }
    [DataMember(Order = 2)] public string? InternalSessionId { get; set; }
    [DataMember(Order = 3)] public string Code { get; set; } = "INTERNAL";
    [DataMember(Order = 4)] public string Message { get; set; } = "";
    [DataMember(Order = 5)] public bool Retryable { get; set; }
    [DataMember(Order = 6)] public DateTime Ts { get; set; }
}
