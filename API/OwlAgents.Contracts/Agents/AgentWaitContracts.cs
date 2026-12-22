using System.Runtime.Serialization;
using System.Security.Cryptography;
using System.Text;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Contracts.Agents;

// Esperas durables (owl.AgentWait, mig. 117). Una espera es una OBSERVACION persistida de uno o
// varios turnos: no arranca, no manda y no para sesiones. Sirve para que un cliente HTTP con
// ventanas cortas (ChatGPT, Grok Bot) recupere estado, eventos y miembros de pool tras perder una
// respuesta, sin depender de una peticion abierta ni de memoria del proceso MCP.

[DataContract]
public sealed class AgentWaitMemberRq
{
    // Identidad del miembro dentro de la espera. Vacio = el InternalSessionId.
    [DataMember(Order = 1)] public string? MemberId { get; set; }
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    // Cursor anterior al turno (lastSeq de start/send). Solo progreso POSTERIOR cuenta.
    [DataMember(Order = 3)] public long? AfterSeq { get; set; }
    // Referencia persistida del envio (AgentTurnRefs). Si viene, manda sobre AfterSeq: su Seq es
    // la burbuja del usuario de ESE turno y no se pierde con la poda de salida.
    [DataMember(Order = 4)] public string? TurnRef { get; set; }
}

[DataContract]
public sealed class RegisterAgentWaitRq
{
    // Vacio = se deriva de los miembros y anclas: repetir el mismo registro devuelve la misma espera.
    [DataMember(Order = 1)] public string? IdempotencyKey { get; set; }
    [DataMember(Order = 2)] public string? PoolId { get; set; }
    [DataMember(Order = 3)] public List<AgentWaitMemberRq> Members { get; set; } = [];
    // Silencio de un turno activo tras el que se emite 'inactive' (diagnostico, no terminal). 0 = nunca.
    [DataMember(Order = 4)] public int? InactivitySeconds { get; set; }
    // Plazo LOGICO de la observacion. Vencido, la espera pasa a 'expired'; el agente sigue.
    [DataMember(Order = 5)] public int? DeadlineSeconds { get; set; }
    // Etiqueta declarada por el cliente (chatgpt, grok, mcp...). Solo diagnostico, nunca autoriza.
    [DataMember(Order = 6)] public string? ClientKind { get; set; }
}

[DataContract]
public sealed class RegisterAgentWaitRs
{
    [DataMember(Order = 1)] public AgentWaitData? Wait { get; set; }
    // false = replay idempotente de una espera ya registrada.
    [DataMember(Order = 2)] public bool Created { get; set; }
}

[DataContract]
public sealed class GetAgentWaitResultRq
{
    [DataMember(Order = 1)] public string WaitId { get; set; } = "";
    // Cursor de eventos. Leer no consume: el mismo cursor devuelve el mismo rango.
    [DataMember(Order = 2)] public long AfterEventId { get; set; }
    [DataMember(Order = 3)] public int MaxEvents { get; set; } = 100;
}

[DataContract]
public sealed class GetAgentWaitResultRs
{
    [DataMember(Order = 1)] public AgentWaitData? Wait { get; set; }
    [DataMember(Order = 2)] public List<AgentWaitEventData> Events { get; set; } = [];
    [DataMember(Order = 3)] public long NextEventId { get; set; }
    [DataMember(Order = 4)] public bool HasMoreEvents { get; set; }
}

[DataContract]
public sealed class CancelAgentWaitRq
{
    [DataMember(Order = 1)] public string WaitId { get; set; } = "";
}

[DataContract]
public sealed class CancelAgentWaitRs
{
    [DataMember(Order = 1)] public AgentWaitData? Wait { get; set; }
    // false = ya era terminal: cancelar una observacion terminada no cambia nada.
    [DataMember(Order = 2)] public bool Cancelled { get; set; }
}

[DataContract]
public sealed class AgentWaitData
{
    [DataMember(Order = 1)] public string WaitId { get; set; } = "";
    [DataMember(Order = 2)] public string Mode { get; set; } = AgentWaitModes.Single;
    [DataMember(Order = 3)] public string? PoolId { get; set; }
    [DataMember(Order = 4)] public string Status { get; set; } = AgentWaitStatuses.Active;
    [DataMember(Order = 5)] public long LastEventId { get; set; }
    [DataMember(Order = 6)] public int InactivitySeconds { get; set; }
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 8)] public DateTime UpdatedAt { get; set; }
    [DataMember(Order = 9)] public DateTime ExpiresAt { get; set; }
    [DataMember(Order = 10)] public DateTime? CompletedAt { get; set; }
    [DataMember(Order = 11)] public bool IsTerminal { get; set; }
    [DataMember(Order = 12)] public bool WaitingForInput { get; set; }
    [DataMember(Order = 13)] public List<AgentWaitMemberData> Members { get; set; } = [];
}

[DataContract]
public sealed class AgentWaitMemberData
{
    [DataMember(Order = 1)] public string MemberId { get; set; } = "";
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string? TurnRef { get; set; }
    [DataMember(Order = 4)] public long AnchorSeq { get; set; }
    // Ultimo Seq observado por el coordinador; leer la salida desde AnchorSeq da el turno entero.
    [DataMember(Order = 5)] public long LastObservedSeq { get; set; }
    [DataMember(Order = 6)] public bool ProgressSeen { get; set; }
    [DataMember(Order = 7)] public string State { get; set; } = AgentWaitMemberStates.Pending;
    [DataMember(Order = 8)] public SessionStatus? SessionStatus { get; set; }
    [DataMember(Order = 9)] public List<string> WaitingQuestionIds { get; set; } = [];
    [DataMember(Order = 10)] public bool Inactive { get; set; }
    [DataMember(Order = 11)] public DateTime LastProgressAt { get; set; }
    [DataMember(Order = 12)] public DateTime? ResolvedAt { get; set; }
}

[DataContract]
public sealed class AgentWaitEventData
{
    [DataMember(Order = 1)] public long EventId { get; set; }
    [DataMember(Order = 2)] public string? MemberId { get; set; }
    [DataMember(Order = 3)] public string? InternalSessionId { get; set; }
    [DataMember(Order = 4)] public string Type { get; set; } = "";
    [DataMember(Order = 5)] public SessionStatus? SessionStatus { get; set; }
    [DataMember(Order = 6)] public long? SourceSeq { get; set; }
    [DataMember(Order = 7)] public string? QuestionRequestId { get; set; }
    [DataMember(Order = 8)] public string? Detail { get; set; }
    [DataMember(Order = 9)] public DateTime CreatedAt { get; set; }
}

public static class AgentWaitModes
{
    public const string Single = "single";
    public const string Pool = "pool";
}

public static class AgentWaitStatuses
{
    public const string Active = "active";
    public const string WaitingForInput = "waiting_for_input";
    // Todos los miembros terminaron (completed, failed o stopped: ver cada miembro).
    public const string Completed = "completed";
    // Vencio el plazo logico de la observacion. Las sesiones NO se tocan.
    public const string Expired = "expired";
    // El cliente dejo de observar. Las sesiones NO se tocan: parar es owl_agent_stop.
    public const string Cancelled = "cancelled";

    public static bool IsTerminal(string? status)
        => status is Completed or Expired or Cancelled;
}

public static class AgentWaitMemberStates
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string WaitingForInput = "waiting_for_input";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Stopped = "stopped";

    public static bool IsTerminal(string? state)
        => state is Completed or Failed or Stopped;
}

public static class AgentWaitEventTypes
{
    public const string Started = "started";
    public const string Progressed = "progressed";
    public const string WaitingForInput = "waiting_for_input";
    public const string Resumed = "resumed";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Stopped = "stopped";
    // Diagnostico NO terminal: un turno activo lleva InactivitySeconds sin progreso. Nunca para nada.
    public const string Inactive = "inactive";
}

/// <summary>
/// Referencia persistida de un turno: el SourceEventId de la burbuja del usuario que escribe el
/// Business al arrancar o al mandar (owl.AgentSessionOutputDedup conserva su Seq aunque la salida se
/// pode). Es opaca y derivada de la idempotency key, que no se puede recuperar a partir de ella.
/// </summary>
public static class AgentTurnRefs
{
    private const string StartPrefix = "user:start:";
    private const string SendPrefix = "user:";

    public static string ForStart(string idempotencyKey) => StartPrefix + Hash(idempotencyKey);

    public static string ForSend(string idempotencyKey) => SendPrefix + Hash(idempotencyKey);

    public static bool IsValid(string? turnRef)
        => turnRef is { Length: > 5 and <= 200 } value &&
           value.StartsWith(SendPrefix, StringComparison.Ordinal) &&
           value.All(c => char.IsAsciiLetterOrDigit(c) || c == ':');

    public static string Hash(string value)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? "")));
}
