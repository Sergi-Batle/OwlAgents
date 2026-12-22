using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Columnas de owl.AgentSession. InternalSessionId (GUID string) es la clave del backend expuesta al
// movil; ExternalSessionId es la id nativo del provider, capturada en SessionStarted (null hasta entonces).
[DataContract]
public sealed class AgentSessionData
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string MachineId { get; set; } = "";
    [DataMember(Order = 3)] public string OwnerUserId { get; set; } = "";
    [DataMember(Order = 4)] public string IdempotencyKey { get; set; } = "";
    [DataMember(Order = 5)] public string? ExternalSessionId { get; set; }
    [DataMember(Order = 6)] public string Provider { get; set; } = "";
    [DataMember(Order = 7)] public string Repo { get; set; } = "";
    [DataMember(Order = 8)] public string? Worktree { get; set; }
    [DataMember(Order = 9)] public string Prompt { get; set; } = "";
    [DataMember(Order = 10)] public SessionStatus Status { get; set; } = SessionStatus.Queued;
    [DataMember(Order = 11)] public string? StatusReason { get; set; }
    [DataMember(Order = 12)] public long LastSeq { get; set; }
    [DataMember(Order = 13)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 14)] public DateTime? StartedAt { get; set; }
    [DataMember(Order = 15)] public DateTime? EndedAt { get; set; }
    [DataMember(Order = 17)] public int? LlmTypeID { get; set; }
    [DataMember(Order = 18)] public int? PromptID { get; set; }
    // Nivel de thinking del provider (low/medium/high/xhigh/max/ultracode); NULL = default del provider.
    [DataMember(Order = 19)] public string? Thinking { get; set; }
    // Vinculo generico con el dominio que pidio la sesion (mig. 025): el servidor de agentes no
    // interpreta estos valores, solo los persiste y los devuelve. Una sesion nacida de un ticket de
    // the issue tracker llega con ExternalRefType="ticket" y ExternalRefId=<ExternalIssue>.
    [DataMember(Order = 20)] public string? ExternalRefType { get; set; }
    [DataMember(Order = 21)] public string? ExternalRefId { get; set; }
    // Etiquetas libres del consumidor, serializadas como JSON.
    [DataMember(Order = 22)] public string? Metadata { get; set; }
    // Titulo de la sesion (los managers lo usan donde su CLI lo soporta).
    [DataMember(Order = 23)] public string? Title { get; set; }
    // Workspace del catalogo en el que corre (mig. 026). NULL = sesion creada con ruta libre (legacy).
    [DataMember(Order = 24)] public string? WorkspaceId { get; set; }
    // Cooperacion entre sesiones (mig. 118). Todo NULL en las sesiones legacy. Un hijo hereda el
    // grupo del padre; rol y capacidades son descriptivos y no autorizan nada.
    [DataMember(Order = 25)] public int? AgentsGroupID { get; set; }
    [DataMember(Order = 26)] public string? ParentInternalSessionId { get; set; }
    [DataMember(Order = 27)] public string? AgentRole { get; set; }
    // Lista normalizada (minusculas, sin duplicados) separada por comas.
    [DataMember(Order = 28)] public string? AgentCapabilities { get; set; }
    // Resumen de tareas (mig. 119). Null si no hay fila o la tabla aun no existe.
    [DataMember(Order = 29)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentTodoSummary? TodoSummary { get; set; }
}
