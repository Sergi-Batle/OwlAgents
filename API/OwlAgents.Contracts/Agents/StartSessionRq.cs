using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// El movil pide iniciar una sesion de agente en una maquina. Provider vacio => DefaultProvider.
[DataContract]
public sealed class StartSessionRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public string Provider { get; set; } = "";
    // Ruta libre (legacy). Solo se acepta con Agents:AllowRawPaths = true; el camino nuevo es
    // WorkspaceId + RelativePath, que acota donde puede ejecutarse un agente.
    [DataMember(Order = 3)] public string Repo { get; set; } = "";
    [DataMember(Order = 4)] public string? Worktree { get; set; }
    [DataMember(Order = 5)] public string Prompt { get; set; } = "";
    // Opcional: si el movil reintenta, reenvia la misma clave para no duplicar la sesion. Si viene
    // vacia el backend genera una.
    [DataMember(Order = 6)] public string? IdempotencyKey { get; set; }
    // Sesiones libres de desktop pueden fijar el modelo del lookup y su thinking. Ambos son
    // opcionales para mantener compatibilidad con clientes que solo mandan Provider.
    [DataMember(Order = 7)] public int? LlmTypeID { get; set; }
    [DataMember(Order = 8)] public string? Thinking { get; set; }
    // Titulo de la sesion; los managers lo aplican donde su CLI lo soporta (nombre de thread/sesion).
    [DataMember(Order = 10)] public string? Title { get; set; }
    // Vinculo libre con el dominio del consumidor: "ticket"/"job"/"issue"... + su identificador.
    // OwlCore no los interpreta; solo los persiste y los devuelve para poder filtrar y auditar.
    [DataMember(Order = 11)] public string? ExternalRefType { get; set; }
    [DataMember(Order = 12)] public string? ExternalRefId { get; set; }
    // Etiquetas libres del consumidor; se guardan serializadas como JSON.
    [DataMember(Order = 13)] public Dictionary<string, string>? Metadata { get; set; }
    // Workspace del catalogo (owl.AgentWorkspace) donde arrancar. Sustituye a Repo.
    [DataMember(Order = 14)] public string? WorkspaceId { get; set; }
    // Subruta DENTRO del workspace (p.ej. un worktree o un subrepo). Debe quedar dentro de RootPath.
    [DataMember(Order = 15)] public string? RelativePath { get; set; }
    // Input rico. Prompt se conserva para clientes legacy y se normaliza a un bloque text.
    [DataMember(Order = 16)] public List<AgentInputItemData>? Input { get; set; }
    // Prompt de la biblioteca (owl.Prompt) con el que se compuso la sesion. Es dato del propio servidor
    // de agentes: se persiste para poder auditar con que plantilla se arranco.
    [DataMember(Order = 17)] public int? PromptID { get; set; }
    // Cooperacion (mig. 118), todo opcional. Con padre, la sesion hereda el grupo del padre (si el
    // padre no tenia, se le crea uno o se le une al pedido). Sin padre y con grupo, nace raiz del
    // grupo: es el caso del coordinador externo (ChatGPT) que no es una sesion Owl.
    [DataMember(Order = 18)] public int? AgentsGroupID { get; set; }
    [DataMember(Order = 19)] public string? ParentInternalSessionId { get; set; }
    [DataMember(Order = 20)] public string? AgentRole { get; set; }
    [DataMember(Order = 21)] public List<string>? AgentCapabilities { get; set; }
    // Id nativo opcional para clientes que descubren modelos directamente desde el CLI.
    [DataMember(Order = 22)] public string? Model { get; set; }
}
