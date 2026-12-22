namespace OwlAgents.Core.Models;

/// <summary>
/// Un mensaje logico de la sesion, ya plegado desde las filas append-only que devuelve la API. Ver
/// <c>AgentTranscript</c> para la regla exacta de plegado (part / final / rewrite).
/// </summary>
public sealed record AgentMessage(
    string Stream,
    long FirstSeq,
    long LastSeq,
    DateTime Ts,
    string Text,
    string? MessageId = null,
    string? Title = null,
    string? Detail = null,
    bool Sealed = false);

/// <summary>
/// Un proveedor de agente: su clave de routing y sus capacidades declaradas, mas el
/// <c>AgentProviderTypeID</c> del catalogo cuando existe fila en <c>owl.AgentProviderType</c>. Un
/// proveedor registrado en el runtime pero sin fila sale con id nulo: es un hueco del catalogo, no
/// un proveedor inexistente.
/// </summary>
public sealed record AgentProviderInfo(
    string ProviderKey,
    string Name,
    int? AgentProviderTypeID,
    IReadOnlyList<string> Aliases,
    bool SupportsResume,
    bool SupportsSteering,
    bool SupportsFileChanges,
    bool SupportsUsageReporting,
    bool SupportsImages,
    bool SupportsFollowUp,
    bool SupportsManualCompaction,
    bool SupportsSessionListing,
    IReadOnlyList<string> ThinkingLevels,
    string? ThinkingNote);

public sealed record AgentProvidersResult(
    IReadOnlyList<AgentProviderInfo> Providers,
    int Count,
    string DefaultThinkingNote = "");

/// <summary>
/// Identidad del PC donde corre este MCP. Va en la respuesta de maquinas para que el llamador no
/// tenga que ejecutar comandos para saber en que PC esta ni con que usuario de Windows corre.
/// </summary>
public sealed record HostInfo(
    string MachineName,
    string UserName,
    string UserDomain,
    string UserProfile,
    string Os);

/// <summary>
/// Maquinas registradas, mas el host local. <c>LocalMachineId</c> es la fila que corresponde a este
/// PC, o <c>null</c> si el host no esta registrado en la API: en ese caso un arranque sin
/// <c>machineId</c> tiene que elegir maquina a mano.
/// </summary>
public sealed record AgentMachinesResult(
    IReadOnlyList<MachineData> Machines,
    int Count,
    HostInfo? Host = null,
    string? LocalMachineId = null)
{
    public IReadOnlyList<string>? UnavailablePeers { get; init; }
}

public sealed record AgentWorkspacesResult(
    IReadOnlyList<AgentWorkspaceData> Workspaces,
    int Count);

public sealed record AgentModelsResult(
    string Provider,
    IReadOnlyList<LlmTypeData> Models,
    int Count);

/// <summary>Prompt de <c>owl.Prompt</c> asignado a la configuracion en <c>owl.AgentPrompt</c>.</summary>
public sealed record AgentConfigPrompt(
    int AgentPromptID,
    int PromptID,
    string Name);

/// <summary>
/// Una fila de <c>owl.Agent</c> ya resuelta contra <c>owl.LlmType</c>. El <c>Name</c> es lo que
/// acepta <c>owl_agent_start</c> como <c>agent</c>; <c>Provider</c>, <c>ModelId</c> y
/// <c>ThinkingOptions</c> son informativos, porque el arranque los toma de aqui y no del llamador.
/// <c>DefaultThinking</c> es el nivel con el que arranca el agente cuando no se pasa ninguno; vacio
/// significa <c>high</c>.
/// Una configuracion cuyo <c>LlmTypeID</c> no aparezca en el catalogo sale con <c>Provider</c> vacio
/// y sin <c>ModelId</c>: es un hueco del catalogo, y con ella no se puede arrancar.
/// </summary>
public sealed record AgentConfigInfo(
    int AgentConfigID,
    string Name,
    int LlmTypeID,
    string LlmTypeName,
    string Provider,
    IReadOnlyList<string> ThinkingOptions,
    IReadOnlyList<AgentConfigPrompt> Prompts,
    string? ModelId = null,
    string? DefaultThinking = null);

public sealed record AgentListResult(
    IReadOnlyList<AgentConfigInfo> Agents,
    int Count,
    bool IncludePrompts = false);

/// <summary>
/// Una fila de <c>owl.Prompt</c> vista desde consola. <c>Value</c> solo viaja cuando se pide el
/// texto: la biblioteca entera con el cuerpo de cada plantilla no cabe en el limite de tokens de un
/// cliente MCP, asi que el listado corto lleva <c>Length</c> y la primera linea.
/// </summary>
public sealed record AgentPromptInfo(
    int PromptID,
    string Name,
    string FirstLine,
    int Length,
    DateTime ModifiedDate,
    string? Value = null);

/// <summary>Biblioteca de prompts. <c>IncludeValue</c> dice si las filas traen el texto entero.</summary>
public sealed record AgentPromptListResult(
    IReadOnlyList<AgentPromptInfo> Prompts,
    int Count,
    bool IncludeValue = false);

/// <summary>Alta o edicion de un prompt. <c>Created</c> distingue una de otra.</summary>
public sealed record AgentPromptSaveResult(AgentPromptInfo Prompt, bool Created);

/// <summary>
/// Preset de arranque de <c>owl.AgentSessionConfig</c> visto desde consola: con que agente arranca
/// y, si lo tiene, con que prompt de la biblioteca. <c>TicketStatus</c> e <c>IsDevSession</c> son
/// etiquetas del consumidor (la parte the issue tracker); el arranque no cambia por ellas, pero viajan en la
/// metadata de la sesion para poder filtrarla despues.
/// </summary>
public sealed record AgentSessionConfigInfo(
    int AgentSessionConfigID,
    string Name,
    int AgentID,
    string AgentName,
    int? PromptID = null,
    string? PromptName = null,
    string? TicketStatus = null,
    bool IsDevSession = false);

/// <summary>
/// Catalogo de presets. <c>DevOnly</c> dice si se filtro a los de desarrollo, para que un catalogo
/// vacio no se confunda con "no hay presets".
/// </summary>
public sealed record AgentSessionConfigListResult(
    IReadOnlyList<AgentSessionConfigInfo> SessionConfigs,
    int Count,
    bool DevOnly = false);

/// <summary>
/// Listado de sesiones. <c>Count</c> son las devueltas y <c>Total</c> las que hay: cuando
/// <c>Truncated</c> es cierto se recorto a las mas recientes para que la respuesta quepa en el limite
/// de tokens del cliente. Subir <c>limit</c> devuelve mas.
/// </summary>
public sealed record AgentSessionListResult(
    IReadOnlyList<AgentSessionData> Sessions,
    int Count,
    bool IncludeCompleted = false,
    string? MachineId = null,
    int Total = 0,
    bool Truncated = false,
    string? WorkspaceId = null,
    int Offset = 0,
    int? NextOffset = null,
    bool HasMore = false,
    bool OnlyUnassigned = false);

/// <summary>
/// Resultado de arrancar una sesion. <c>Messages</c> solo trae contenido si se pidio esperar.
/// <c>Running</c> dice que el manager confirmo el arranque del CLI; <c>StartTimedOut</c> que la
/// sesion seguia encolada al agotarse la confirmacion de 20 s, que es un arranque lento y no una
/// sesion fallida. El handle util es siempre <c>Session.InternalSessionId</c>.
/// </summary>
public sealed record AgentStartResult(
    AgentSessionData Session,
    string Destination,
    IReadOnlyList<AgentMessage> Messages,
    long LastSeq,
    bool Waited = false,
    bool TimedOut = false,
    bool Running = false,
    bool StartTimedOut = false,
    bool WaitingForInput = false,
    IReadOnlyList<AgentQuestionData>? PendingQuestions = null)
{
    public bool HasMore { get; init; }
    public bool ResponseLimitReached { get; init; }
}

public sealed record AgentTurnResult(
    string InternalSessionId,
    AgentSessionData? Session,
    IReadOnlyList<AgentMessage> Messages,
    long LastSeq,
    bool Waited = false,
    bool TimedOut = false,
    bool WaitingForInput = false,
    IReadOnlyList<AgentQuestionData>? PendingQuestions = null,
    // Solo en un mensaje identificado entre agentes (senderSessionId): como se entrego.
    SendAgentMessageRs? AgentMessage = null)
{
    public bool HasMore { get; init; }
    public bool ResponseLimitReached { get; init; }
}

public sealed record AgentOutputResult(
    string InternalSessionId,
    AgentSessionData? Session,
    IReadOnlyList<AgentMessage> Messages,
    long LastSeq,
    SessionUsageData? Usage = null,
    bool Waited = false,
    bool TimedOut = false,
    bool Inactive = false,
    bool WaitingForInput = false,
    IReadOnlyList<AgentQuestionData>? PendingQuestions = null)
{
    public bool HasMore { get; init; }
    public bool ResponseLimitReached { get; init; }
}

public sealed record AgentQuestionsResult(
    string InternalSessionId,
    IReadOnlyList<AgentQuestionData> Questions,
    int Count,
    bool WaitingForInput);

public sealed record AgentQuestionAnswerResult(
    string InternalSessionId,
    string QuestionRequestId,
    string State,
    bool Applied,
    bool Replayable,
    string? Code = null,
    string? Note = null);

public sealed record AgentStopResult(
    string InternalSessionId,
    AgentSessionData? Session);

public sealed record AgentModelChangeResult(AgentSessionData Session);

public sealed record AgentUsageResult(
    string InternalSessionId,
    SessionUsageData? Summary,
    IReadOnlyList<SessionUsageData> History,
    long LastUsageId);

public sealed record AgentFileChangesResult(
    string InternalSessionId,
    IReadOnlyList<SessionFileChangeData> Changes,
    int Count,
    long LastSeq);

public sealed record AgentPoolStartedMember(
    string MemberId,
    AgentStartResult? Start = null,
    AgentPoolCursor? Cursor = null,
    string? Error = null);

/// <summary>
/// Resultado de arrancar un pool. <c>StartedCount</c> son los miembros con handle y
/// <c>RunningCount</c> aquellos cuyo CLI confirmo el arranque dentro de la confirmacion de 20 s. Un
/// miembro con handle pero sin confirmar no es un fallo: arranco lento y se sigue esperando igual.
/// </summary>
public sealed record AgentPoolStartResult(
    string PoolId,
    IReadOnlyList<AgentPoolStartedMember> Members,
    int Count,
    int StartedCount,
    int FailedCount,
    int RunningCount = 0);

public sealed record AgentPoolReadyMember(
    string MemberId,
    string InternalSessionId,
    AgentOutputResult? Output = null,
    string? Error = null);

/// <summary>
/// Resultado de wait-any. <c>Ready</c> se procesa ahora y <c>Pending</c> se pasa sin cambios a la
/// siguiente espera; asi el pool se drena respuesta a respuesta sin volver a sondear desde el agente.
/// </summary>
public sealed record AgentPoolWaitResult(
    string PoolId,
    IReadOnlyList<AgentPoolReadyMember> Ready,
    IReadOnlyList<AgentPoolCursor> Pending,
    int ReadyCount,
    int PendingCount,
    bool TimedOut = false);
