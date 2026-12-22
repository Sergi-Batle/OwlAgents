namespace OwlAgents.Core.Models;

// DTOs espejo de OwlAgents.Contracts/Agents, OwlAgents.Contracts/Lookups y las entities de
// OwlAgents.BaseTypes que viajan dentro. Se copian en vez de referenciar el proyecto para que
// OwlAgentsMcp.slnx siga compilando sin la solucion OwlAgents del backend delante, igual que hace OwlDesktop en
// Models/AgentModels.cs. Los NOMBRES deben coincidir con los del backend: la minimal API serializa
// con JsonSerializerDefaults.Web, asi que LlmTypeID viaja como llmTypeID y renombrar aqui romperia
// el binding. AgentContractShapeTests fija esos nombres.

/// <summary>
/// Estado de una sesion en el backend. La API lo serializa como ENTERO (no hay
/// JsonStringEnumConverter), por eso los valores 0..7 son los mismos que
/// OwlAgents.BaseTypes/Enums/Agents/SessionStatus.
/// </summary>
public enum AgentSessionStatus
{
    Unknown = 0,
    Queued = 1,
    Starting = 2,
    Running = 3,

    /// <summary>Fin de turno esperando input. En claude y grok ES el fin normal de una respuesta.</summary>
    Idle = 4,
    Completed = 5,
    Stopped = 6,
    Failed = 7
}

public sealed record AgentSessionData(
    string InternalSessionId = "",
    string MachineId = "",
    string OwnerUserId = "",
    string IdempotencyKey = "",
    string? ExternalSessionId = null,
    string Provider = "",
    string Repo = "",
    string? Worktree = null,
    string Prompt = "",
    AgentSessionStatus Status = AgentSessionStatus.Unknown,
    string? StatusReason = null,
    long LastSeq = 0,
    DateTime? CreatedAt = null,
    DateTime? StartedAt = null,
    DateTime? EndedAt = null,
    int? TicketID = null,
    int? LlmTypeID = null,
    int? PromptID = null,
    string? Thinking = null,
    string? ExternalRefType = null,
    string? ExternalRefId = null,
    string? Metadata = null,
    string? Title = null,
    string? WorkspaceId = null,
    // Cooperacion (mig. 118). null en sesiones legacy o con una API anterior.
    int? AgentsGroupID = null,
    string? ParentInternalSessionId = null,
    string? AgentRole = null,
    string? AgentCapabilities = null);

/// <summary>
/// Una fila append-only de salida. El texto logico de un mensaje NO es una fila: es la
/// concatenacion de <see cref="Chunk"/> por <see cref="Seq"/> dentro del mismo
/// <see cref="MessageId"/>. Ver <c>AgentTranscript</c>.
/// </summary>
public sealed record SessionOutputData(
    string InternalSessionId = "",
    long Seq = 0,
    string Stream = "agent",
    string Chunk = "",
    DateTime Ts = default,
    string? MessageId = null,
    string Phase = "final",
    string? Title = null,
    string? Detail = null);

public sealed record SessionUsageData(
    long UsageId = 0,
    string InternalSessionId = "",
    string? ProviderTurnId = null,
    string Kind = "turn",
    long? InputTokens = null,
    long? OutputTokens = null,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null,
    long? ContextUsedTokens = null,
    long? ContextWindowTokens = null,
    decimal? ContextPercent = null,
    decimal? CostUsd = null,
    string? Purpose = null,
    DateTime? RecordedAt = null,
    string CounterKind = "delta",
    string? Source = null,
    DateTime? ObservedAt = null,
    string? EventId = null,
    long? TotalTokens = null,
    string? ContextKind = null,
    string Freshness = "unknown",
    string? CostCounterKind = null);

public sealed record SessionFileChangeData(
    long Seq = 0,
    string Path = "",
    string Kind = "update",
    string Diff = "",
    DateTime? Ts = null);

public sealed record AgentWorkspaceData(
    string WorkspaceId = "",
    string Name = "",
    string RootPath = "",
    string? AllowedProviders = null,
    int MaxConcurrentSessions = 0,
    bool IsEnabled = true,
    DateTime? CreatedAt = null);

public sealed record AgentProviderCapabilitiesData(
    string ProviderKey = "",
    IReadOnlyList<string>? Aliases = null,
    bool SupportsResume = false,
    bool SupportsSteering = false,
    bool SupportsFileChanges = false,
    bool SupportsUsageReporting = false,
    bool SupportsImages = false,
    bool SupportsFollowUp = false,
    bool SupportsManualCompaction = false,
    bool SupportsSessionListing = false,
    IReadOnlyList<string>? ThinkingLevels = null,
    string? ThinkingNote = null);

public sealed record AgentProviderTypeData(
    int AgentProviderTypeID = 0,
    string Name = "",
    string ProviderKey = "");

public sealed record LlmTypeData(
    int LlmTypeID = 0,
    int AgentProviderTypeID = 0,
    string Name = "",
    string ProviderKey = "",
    string? ModelId = null,
    string? ThinkingOptions = null);

/// <summary>
/// Fila de <c>owl.Agent</c>: una configuracion de agente con nombre propio, apuntando al modelo de
/// <c>owl.LlmType</c> con el que se arranca. El backend la devuelve ya resuelta contra el catalogo,
/// con la <c>ProviderKey</c> del proveedor y el <c>ModelId</c> ejecutable, porque son los valores
/// que decide un arranque. Una configuracion cuyo modelo falte del catalogo llega con
/// <c>ProviderKey</c> vacia en vez de desaparecer de la lista.
/// </summary>
public sealed record AgentConfigData(
    int AgentConfigID = 0,
    int LlmTypeID = 0,
    string LlmTypeName = "",
    string Name = "",
    string? Description = null,
    string? DefaultThinking = null,
    string ProviderKey = "",
    string? ModelId = null,
    string? ThinkingOptions = null);

/// <summary>
/// Fila de <c>owl.Prompt</c>. <c>Value</c> es el texto de la plantilla, que es lo que se antepone al
/// prompt del llamador cuando una sesion arranca desde un preset.
/// </summary>
public sealed record PromptData(
    int PromptID = 0,
    string Name = "",
    string Value = "",
    DateTime ModifiedDate = default);

/// <summary>
/// Preset de arranque de <c>owl.AgentSessionConfig</c>: el agente con el que arrancar y,
/// opcionales, el prompt de la biblioteca y el estado de ticket al que va atado. <c>IsDevSession</c>
/// marca los presets cuyas sesiones se usan en la parte the issue tracker.
/// </summary>
public sealed record AgentSessionConfigData(
    int AgentSessionConfigID = 0,
    string Name = "",
    int AgentID = 0,
    string AgentName = "",
    int? PromptID = null,
    string? PromptName = null,
    int? TicketStatusID = null,
    string? TicketStatusName = null,
    bool IsDevSession = false,
    DateTime CreateDate = default,
    DateTime ModifiedDate = default);

/// <summary>Asignacion de un prompt de <c>owl.Prompt</c> a una configuracion de agente.</summary>
public sealed record AgentPromptData(
    int AgentPromptID = 0,
    int AgentID = 0,
    int PromptID = 0,
    string PromptName = "");

public sealed record MachineData(
    string MachineId = "",
    string OwnerUserId = "",
    string DisplayName = "",
    bool IsOnline = false,
    bool RuntimeAvailable = false,
    DateTime? LastSeenAt = null,
    DateTime? CreatedAt = null);

// ---- Rq / Rs ----

public sealed record StartSessionRq
{
    public string MachineId { get; init; } = "";

    public string Provider { get; init; } = "";

    /// <summary>Ruta libre; solo la acepta la API con Agents:AllowRawPaths = true.</summary>
    public string Repo { get; init; } = "";

    public string? Worktree { get; init; }

    public string Prompt { get; init; } = "";

    public string? IdempotencyKey { get; init; }

    public int? LlmTypeID { get; init; }

    /// <summary>
    /// Prompt de la biblioteca con el que se compuso la sesion. La API no lo interpreta: lo guarda
    /// para poder auditar con que plantilla se arranco.
    /// </summary>
    public int? PromptID { get; init; }

    public string? Thinking { get; init; }

    public string? Title { get; init; }

    public string? ExternalRefType { get; init; }

    public string? ExternalRefId { get; init; }

    public Dictionary<string, string>? Metadata { get; init; }

    /// <summary>Workspace del catalogo owl.AgentWorkspace. Sustituye a Repo.</summary>
    public string? WorkspaceId { get; init; }

    /// <summary>Subruta dentro del workspace. Debe quedar dentro de su RootPath.</summary>
    public string? RelativePath { get; init; }

    /// <summary>Grupo de agentes (mig. 118). Con padre se hereda el del padre.</summary>
    public int? AgentsGroupID { get; init; }

    public string? ParentInternalSessionId { get; init; }

    public string? AgentRole { get; init; }

    public IReadOnlyList<string>? AgentCapabilities { get; init; }
}

public sealed record StartSessionRs(AgentSessionData? Session = null);

public sealed record SendSessionMessageRq
{
    public string InternalSessionId { get; init; } = "";

    public string Message { get; init; } = "";

    public string? IdempotencyKey { get; init; }

    /// <summary>auto | turn | steer | followUp. Vacio = el backend decide por estado y capabilities.</summary>
    public string? Kind { get; init; }

    /// <summary>
    /// Sesion de grupo: anade al runtime el bloque de contexto de la sesion (id, grupo, padre y su
    /// credencial). null no viaja, asi el cuerpo de un send legacy no cambia.
    /// </summary>
    public bool? IncludeSessionContext { get; init; }
}

public sealed record StopSessionRq
{
    public string InternalSessionId { get; init; } = "";

    public string? IdempotencyKey { get; init; }
}

public sealed record GetSessionOutputRq
{
    public string InternalSessionId { get; init; } = "";

    public long AfterSeq { get; init; }

    public int MaxLines { get; init; } = 500;
    public bool? IncludeSessionDetails { get; init; }
    public long? KnownUsageThroughSeq { get; init; }
}

public sealed record GetSessionOutputRs(
    IReadOnlyList<SessionOutputData>? Output = null,
    long LastSeq = 0,
    SessionUsageData? UsageSummary = null,
    AgentSessionData? Session = null,
    bool WaitingForInput = false,
    IReadOnlyList<AgentQuestionData>? PendingQuestions = null);

public sealed class AgentQuestionOptionData
{
    public string Label { get; set; } = "";
    public string? Description { get; set; }
    public string? Preview { get; set; }
}

public sealed class AgentQuestionItemData
{
    public string QuestionId { get; set; } = "";
    public string Question { get; set; } = "";
    public string? Header { get; set; }
    public bool MultiSelect { get; set; }
    public bool AllowFreeform { get; set; }
    public bool Secret { get; set; }
    public bool AllowEmpty { get; set; }
    public string? Placeholder { get; set; }
    public List<AgentQuestionOptionData> Options { get; set; } = [];
}

public sealed class AgentQuestionData
{
    public string QuestionRequestId { get; set; } = "";
    public string InternalSessionId { get; set; } = "";
    public string Provider { get; set; } = "";
    public string CorrelationId { get; set; } = "";
    public string? Method { get; set; }
    public string? ThreadId { get; set; }
    public string? TurnId { get; set; }
    public string? ItemId { get; set; }
    public string? ToolUseId { get; set; }
    public string State { get; set; } = "pending";
    public bool Replayable { get; set; } = true;
    public bool HasSecret { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? Resolution { get; set; }
    public int? TimeoutMs { get; set; }
    public List<AgentQuestionItemData> Questions { get; set; } = [];
}

public sealed class AgentQuestionAnswerData
{
    public string QuestionId { get; set; } = "";
    public List<string> Selected { get; set; } = [];
    public string? Text { get; set; }
}

public sealed class ListAgentQuestionsRq
{
    public string InternalSessionId { get; set; } = "";
    public bool IncludeResolved { get; set; }
}

public sealed class ListAgentQuestionsRs
{
    public List<AgentQuestionData> Questions { get; set; } = [];
}

public sealed class AnswerAgentQuestionRq
{
    public string InternalSessionId { get; set; } = "";
    public string QuestionRequestId { get; set; } = "";
    public string? IdempotencyKey { get; set; }
    public bool Cancel { get; set; }
    public List<AgentQuestionAnswerData> Answers { get; set; } = [];
}

public sealed class AnswerAgentQuestionRs
{
    public AgentQuestionData? Question { get; set; }
    public bool Applied { get; set; }
    public bool Replayable { get; set; }
    public string? Code { get; set; }
    public string? Note { get; set; }
}

public sealed class CancelAgentQuestionRq
{
    public string InternalSessionId { get; set; } = "";
    public string QuestionRequestId { get; set; } = "";
    public string? IdempotencyKey { get; set; }
}

public sealed class AgentQuestionAnswerInput
{
    public string QuestionId { get; set; } = "";
    public string[]? Selected { get; set; }
    public string? Text { get; set; }
}

public sealed record GetSessionsRq
{
    public string? MachineId { get; init; }
    public bool IncludeCompleted { get; init; }
    public int? Limit { get; init; }
    public int Offset { get; init; }
    public string? WorkspaceId { get; init; }
    public bool OnlyUnassigned { get; init; }
    public bool IncludeContent { get; init; } = true;
    public int? AgentsGroupID { get; init; }
}

public sealed record GetSessionsRs(IReadOnlyList<AgentSessionData>? Sessions = null, int? Total = null);

public sealed record UpdateSessionModelRq
{
    public string InternalSessionId { get; init; } = "";

    public int LlmTypeID { get; init; }

    /// <summary>Null = conservar el thinking actual; vacio no es valido.</summary>
    public string? Thinking { get; init; }
}

public sealed record UpdateSessionModelRs(AgentSessionData? Session = null);

public sealed record GetSessionFileChangesRq
{
    public string InternalSessionId { get; init; } = "";
}

/// <summary>
/// El backend devuelve la cronologia COMPLETA de la sesion: este contrato no tiene cursor. El
/// recorte por <c>--after-seq</c> lo hace owl con el Seq de cada fila.
/// </summary>
public sealed record GetSessionFileChangesRs(IReadOnlyList<SessionFileChangeData>? Changes = null);

public sealed record GetSessionUsageRs(
    SessionUsageData? Summary = null,
    IReadOnlyList<SessionUsageData>? History = null,
    long LastUsageId = 0);

public sealed record GetAgentWorkspacesRs(IReadOnlyList<AgentWorkspaceData>? Workspaces = null);

public sealed record GetAgentProviderCapabilitiesRs(
    IReadOnlyList<AgentProviderCapabilitiesData>? Providers = null);

public sealed record GetAgentProvidersRq;

public sealed record GetAgentProvidersRs(IReadOnlyList<AgentProviderTypeData>? AgentProviders = null);

public sealed record GetLlmTypesRq
{
    /// <summary>Filtro opcional por proveedor; null = todos los modelos.</summary>
    public int? AgentProviderTypeID { get; init; }
}

public sealed record GetLlmTypesRs(IReadOnlyList<LlmTypeData>? LlmTypes = null);

public sealed record GetMachinesRs(IReadOnlyList<MachineData>? Machines = null);

public sealed record GetAgentConfigsRq;

public sealed record GetAgentConfigsRs(IReadOnlyList<AgentConfigData>? Agents = null);

public sealed record GetAgentPromptsRq
{
    public int AgentID { get; init; }
}

public sealed record GetAgentPromptsRs(IReadOnlyList<AgentPromptData>? Prompts = null);

public sealed record GetPromptsRq;

public sealed record GetPromptsRs(IReadOnlyList<PromptData>? Prompts = null);

public sealed record AddPromptRq
{
    public string Name { get; init; } = "";

    public string Value { get; init; } = "";
}

public sealed record AddPromptRs(PromptData? Data = null);

public sealed record UpdatePromptRq
{
    public int PromptID { get; init; }

    public string Name { get; init; } = "";

    public string Value { get; init; } = "";
}

public sealed record GetAgentSessionConfigsRq;

public sealed record GetAgentSessionConfigsRs(
    IReadOnlyList<AgentSessionConfigData>? SessionConfigs = null);
