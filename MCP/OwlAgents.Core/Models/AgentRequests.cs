using System.ComponentModel;

namespace OwlAgents.Core.Models;

/// <summary>
/// Donde puede correr una sesion. Las dos vias que admite la API: un workspace del catalogo
/// (<c>owl.AgentWorkspace</c>) con una subruta opcional dentro, o una ruta libre, que la API solo
/// acepta mientras <c>Agents:AllowRawPaths</c> siga en true. Mezclar las dos es un error de uso, no
/// una preferencia.
/// </summary>
public sealed record AgentDestination(
    string? WorkspaceId = null,
    string? RelativePath = null,
    string? Repo = null,
    string? Worktree = null)
{
    public bool IsWorkspace => !string.IsNullOrWhiteSpace(WorkspaceId);

    public bool IsRawPath => !string.IsNullOrWhiteSpace(Repo) || !string.IsNullOrWhiteSpace(Worktree);

    public string Describe() => IsWorkspace
        ? string.IsNullOrWhiteSpace(RelativePath) ? $"workspace:{WorkspaceId}" : $"workspace:{WorkspaceId}/{RelativePath}"
        : Worktree is { Length: > 0 } worktree ? worktree : Repo ?? "";
}

/// <summary>
/// Como se espera el fin de un turno. <c>Timeout</c> nulo = no esperar. Una
/// <c>InactivityTimeout</c> positiva devuelve el control si un turno activo no cambia de estado ni
/// produce salida durante ese intervalo; no detiene ni altera la sesion.
/// </summary>
public sealed record AgentWaitOptions(
    TimeSpan? Timeout = null,
    string? Stream = null,
    TimeSpan? InactivityTimeout = null)
{
    public bool ShouldWait => Timeout is not null;
}

public sealed record AgentStartRequest
{
    /// <summary>
    /// Configuracion de <c>owl.Agent</c> con la que se arranca: su nombre, o el
    /// <c>AgentConfigID</c> numerico cuando dos configuraciones comparten nombre. De esa fila salen
    /// el proveedor, el modelo y el thinking por defecto, asi que no hay forma de arrancar con un
    /// par proveedor/modelo que nadie haya catalogado. Se puede omitir cuando
    /// <see cref="SessionConfig"/> trae el agente; con los dos manda este, que es el explicito.
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>
    /// Preset de <c>owl.AgentSessionConfig</c> con el que arrancar: su nombre, o el
    /// <c>AgentSessionConfigID</c> numerico. Aporta el agente y, si lo tiene, el prompt de la
    /// biblioteca, que se antepone al <see cref="Prompt"/> del llamador.
    /// </summary>
    public string? SessionConfig { get; init; }

    public required AgentDestination Destination { get; init; }

    /// <summary>
    /// Prompt del llamador. Se puede omitir cuando el preset trae uno: entonces la sesion arranca
    /// con la plantilla sola.
    /// </summary>
    public string? Prompt { get; init; }

    /// <summary>
    /// Nivel explicito. Sin el se usa el del agente, y si el agente no tiene, <c>high</c>.
    /// </summary>
    public string? Thinking { get; init; }

    public string? Title { get; init; }

    public string? MachineId { get; init; }

    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Identidad estable de la tarea logica. Owl la persiste como referencia externa de tipo
    /// <c>task</c> y la usa para detectar sesiones solapadas antes de arrancar otra.
    /// </summary>
    public string? TaskId { get; init; }

    /// <summary>Politica ante otra sesion de la misma tarea: reject | resume | replace.</summary>
    public string? OnConflict { get; init; }

    public string? ExternalRefType { get; init; }

    public string? ExternalRefId { get; init; }

    /// <summary>
    /// Grupo de agentes (mig. 118). Sin padre, la sesion nace raiz del grupo: es lo que usa un
    /// coordinador externo (ChatGPT) que no es una sesion Owl.
    /// </summary>
    public int? AgentsGroupId { get; init; }

    /// <summary>Sesion padre: el hijo hereda su grupo (si el padre no tenia, se crea uno).</summary>
    public string? ParentInternalSessionId { get; init; }

    public string? Role { get; init; }

    public IReadOnlyList<string>? Capabilities { get; init; }

    public AgentWaitOptions Wait { get; init; } = new();
}

public sealed record AgentSendRequest
{
    /// <summary>Destinatario. Se puede omitir solo con <see cref="ReplyHandle"/>.</summary>
    public required string InternalSessionId { get; init; }

    public required string Message { get; init; }

    /// <summary>auto | turn | steer | followUp. Vacio = lo decide el backend.</summary>
    public string? Kind { get; init; }

    public string? IdempotencyKey { get; init; }

    /// <summary>
    /// Remitente identificado (mig. 118): la sesion Owl que escribe. Solo vale con su
    /// <see cref="SenderToken"/>; sin remitente el mensaje es del propietario, como siempre.
    /// </summary>
    public string? SenderSessionId { get; init; }

    public string? SenderToken { get; init; }

    /// <summary>Asa de respuesta recibida en un sobre: responde a quien escribio.</summary>
    public string? ReplyHandle { get; init; }

    /// <summary>Mensaje del propietario a una sesion de grupo: anadir su bloque de contexto.</summary>
    public bool IncludeSessionContext { get; init; }

    public AgentWaitOptions Wait { get; init; } = new();
}

public sealed record AgentOutputRequest
{
    public required string InternalSessionId { get; init; }

    public long AfterSeq { get; init; }

    public int MaxLines { get; init; } = 500;

    public string? Stream { get; init; }

    /// <summary>
    /// Seguir la salida (<c>--follow</c>) es quedarse mirando: no se conforma con el <c>Idle</c> que
    /// ya hubiera, espera a que llegue salida del agente. Un <c>--wait</c> a secas, en cambio,
    /// pregunta por el turno EN CURSO y vuelve en el acto si no hay ninguno.
    /// </summary>
    public bool RequireProgress { get; init; }

    public AgentWaitOptions Wait { get; init; } = new();
}

/// <summary>Miembro declarativo de un pool: Owl arranca todos los miembros concurrentemente.</summary>
public sealed record AgentPoolStartItem
{
    [Description("Unique id of this member inside the pool; it is how the caller tracks its session and cursor.")]
    public required string MemberId { get; init; }

    [Description("Agent configuration to run: the owl.Agent name, or its numeric agentConfigID. owl_agent_list is the catalog. Required unless sessionConfig supplies the agent.")]
    public string? Agent { get; init; }

    [Description("Startup preset to run: the owl.AgentSessionConfig name, or its numeric agentSessionConfigID. It supplies the agent and, when it has one, the library prompt prepended to this member's prompt. owl_agent_session_configs is the catalog.")]
    public string? SessionConfig { get; init; }

    [Description("Initial prompt sent to this member. Required unless sessionConfig carries a prompt.")]
    public string? Prompt { get; init; }

    [Description("Optional thinking level. Defaults to the agent's defaultThinking, and to high when the agent declares none.")]
    public string? Thinking { get; init; }

    [Description("Catalogued workspace id. Use this path or repo, never both.")]
    public string? WorkspaceId { get; init; }

    [Description("Optional path relative to workspaceId.")]
    public string? RelativePath { get; init; }

    [Description("Free repository path. Use this path or workspaceId, never both.")]
    public string? Repo { get; init; }

    [Description("Optional worktree path associated with repo.")]
    public string? Worktree { get; init; }

    [Description("Optional display title for this member's session.")]
    public string? Title { get; init; }

    [Description("Optional machine id on which to run this member.")]
    public string? MachineId { get; init; }

    [Description("Optional key that makes a repeated start return the same session. Omit it to derive one from poolId and memberId.")]
    public string? IdempotencyKey { get; init; }

    [Description("Optional stable logical task id used to detect overlapping sessions.")]
    public string? TaskId { get; init; }

    [Description("Conflict policy for taskId: reject (default), resume or replace.")]
    public string? OnConflict { get; init; }

    [Description("Optional agents group (owl_agent_group_create / owl_agent_groups). Without parentInternalSessionId the member starts as a root of the group.")]
    public int? AgentsGroupId { get; init; }

    [Description("Optional parent session: the member becomes its child and inherits the parent's group.")]
    public string? ParentInternalSessionId { get; init; }

    [Description("Optional descriptive role, e.g. planner, coder, reviewer.")]
    public string? Role { get; init; }

    [Description("Optional descriptive capability tags (lowercase a-z, 0-9, '.', '_', ':', '-').")]
    public string[]? Capabilities { get; init; }
}

/// <summary>
/// Estado reanudable de un miembro pendiente. El llamador conserva los cursores que devuelve Owl y
/// vuelve a pasar solo los miembros pendientes a <c>owl_agent_pool_wait_any</c>.
/// </summary>
public sealed record AgentPoolCursor(
    string MemberId,
    string InternalSessionId,
    long AfterSeq = 0);
