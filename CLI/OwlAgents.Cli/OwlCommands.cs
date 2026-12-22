namespace OwlAgents.Cli;

public abstract record OwlCommand
{
    /// <summary>Print the structured payload instead of the human summary.</summary>
    public bool Json { get; init; }
}

/// <summary><c>owl help</c>, <c>owl --help</c> or a bare <c>owl</c>.</summary>
public sealed record HelpCommand : OwlCommand;

/// <summary>Base de los subcomandos de <c>owlagents agent</c>: todos hablan con OwlAgents.Api.</summary>
public abstract record AgentCommand : OwlCommand;

/// <summary>
/// Peticion de espera del CLI. El parser no toca reloj ni configuracion: guarda lo escrito y el
/// runner traduce <c>Seconds = null</c> al default de OwlOptions (OWLAGENTS_WAIT_SECONDS).
/// </summary>
public sealed record AgentWaitFlag(bool Enabled, int? Seconds = null)
{
    public static AgentWaitFlag None { get; } = new(false);
}

/// <summary><c>owlagents agent providers</c>.</summary>
public sealed record AgentProvidersCommand : AgentCommand;

/// <summary><c>owlagents agent workspaces</c>.</summary>
public sealed record AgentWorkspacesCommand : AgentCommand;

/// <summary><c>owlagents agent machines</c>: maquinas registradas y su presencia.</summary>
public sealed record AgentMachinesCommand : AgentCommand;

/// <summary><c>owlagents agent models</c>: modelos de owl.LlmType de un proveedor.</summary>
public sealed record AgentModelsCommand : AgentCommand
{
    public required string Provider { get; init; }
}

/// <summary><c>owlagents agent list</c>: configuraciones de owl.Agent con su modelo de owl.LlmType.</summary>
public sealed record AgentListCommand : AgentCommand
{
    /// <summary>Prompts asignados en owl.AgentPrompt. Se quitan con <c>--no-prompts</c>.</summary>
    public bool IncludePrompts { get; init; } = true;
}

/// <summary>
/// <c>owlagents agent session-configs</c>: presets de arranque de owl.AgentSessionConfig.
/// </summary>
public sealed record AgentSessionConfigsCommand : AgentCommand
{
    /// <summary>Solo los presets marcados como de desarrollo (<c>--dev-only</c>).</summary>
    public bool DevOnly { get; init; }
}

/// <summary><c>owlagents agent prompts</c>: biblioteca de owl.Prompt.</summary>
public sealed record AgentPromptsCommand : AgentCommand
{
    /// <summary>Una sola fila, con su texto (<c>--id</c>).</summary>
    public int? PromptId { get; init; }

    /// <summary>Texto entero de cada prompt (<c>--with-value</c>).</summary>
    public bool IncludeValue { get; init; }
}

/// <summary><c>owlagents agent prompt-create</c>: alta en owl.Prompt.</summary>
public sealed record AgentPromptCreateCommand : AgentCommand
{
    public required string Name { get; init; }

    /// <summary>Texto literal; el runner resuelve fichero y stdin.</summary>
    public string? ValueText { get; init; }

    public string? ValueFile { get; init; }

    public bool ValueFromStdin { get; init; }
}

/// <summary><c>owlagents agent prompt-update</c>: edicion de una fila de owl.Prompt.</summary>
public sealed record AgentPromptUpdateCommand : AgentCommand
{
    public required int PromptId { get; init; }

    /// <summary>null = conserva el nombre guardado.</summary>
    public string? Name { get; init; }

    public string? ValueText { get; init; }

    public string? ValueFile { get; init; }

    public bool ValueFromStdin { get; init; }
}

/// <summary><c>owlagents agent sessions</c>.</summary>
public sealed record AgentSessionsCommand : AgentCommand
{
    public bool IncludeCompleted { get; init; }

    public string? MachineId { get; init; }

    /// <summary>Tope de filas, las mas recientes primero. <c>0</c> = sin tope (solo en el CLI).</summary>
    public int Limit { get; init; }
    public int Offset { get; init; }
    public string? WorkspaceId { get; init; }
    public bool OnlyUnassigned { get; init; }
    public bool IncludeContent { get; init; }
}

/// <summary><c>owlagents agent start</c>: arranca una sesion nueva.</summary>
public sealed record AgentStartCommand : AgentCommand
{
    /// <summary>
    /// Configuracion de <c>owl.Agent</c>: nombre, o <c>AgentConfigID</c> numerico. Se puede omitir
    /// cuando <see cref="SessionConfig"/> trae el agente; con los dos manda este.
    /// </summary>
    public string? Agent { get; init; }

    /// <summary>
    /// Preset de <c>owl.AgentSessionConfig</c>: nombre, o <c>AgentSessionConfigID</c> numerico.
    /// Aporta el agente y, si lo tiene, el prompt de la biblioteca.
    /// </summary>
    public string? SessionConfig { get; init; }

    public string? Thinking { get; init; }

    public string? WorkspaceId { get; init; }

    public string? RelativePath { get; init; }

    public string? Repo { get; init; }

    public string? Worktree { get; init; }

    /// <summary>Texto de <c>--prompt</c>. El prompt tambien puede venir de fichero o de stdin.</summary>
    public string? PromptText { get; init; }

    public string? PromptFile { get; init; }

    public bool PromptFromStdin { get; init; }

    public string? Title { get; init; }

    public string? MachineId { get; init; }

    public string? IdempotencyKey { get; init; }

    public string? TaskId { get; init; }

    public string? OnConflict { get; init; }

    public string? RefType { get; init; }

    public string? RefId { get; init; }

    public AgentWaitFlag Wait { get; init; } = AgentWaitFlag.None;

    public string? Stream { get; init; }
}

/// <summary><c>owlagents agent send</c>: un turno mas sobre una sesion existente.</summary>
public sealed record AgentSendCommand : AgentCommand
{
    public required string Session { get; init; }

    public string? MessageText { get; init; }

    public string? MessageFile { get; init; }

    public bool MessageFromStdin { get; init; }

    public string? Kind { get; init; }
    public bool ResumeOnly { get; init; }

    public string? IdempotencyKey { get; init; }

    public AgentWaitFlag Wait { get; init; } = AgentWaitFlag.None;

    public string? Stream { get; init; }
}

/// <summary><c>owlagents agent output</c>: salida incremental desde un cursor.</summary>
public sealed record AgentOutputCommand : AgentCommand
{
    public required string Session { get; init; }

    public long AfterSeq { get; init; }

    public int MaxLines { get; init; } = 500;

    public string? Stream { get; init; }

    /// <summary>Imprime la salida segun llega en vez de esperar callado al fin del turno.</summary>
    public bool Follow { get; init; }

    public AgentWaitFlag Wait { get; init; } = AgentWaitFlag.None;
}

/// <summary><c>owlagents agent stop</c>.</summary>
public sealed record AgentStopCommand : AgentCommand
{
    public required string Session { get; init; }
}

/// <summary><c>owlagents agent model</c>: cambia modelo y thinking de una sesion viva.</summary>
public sealed record AgentModelCommand : AgentCommand
{
    public required string Session { get; init; }

    public required string Model { get; init; }

    public string? Thinking { get; init; }
}

/// <summary><c>owlagents agent usage</c>.</summary>
public sealed record AgentUsageCommand : AgentCommand
{
    public required string Session { get; init; }

    public long AfterId { get; init; }

    public int Limit { get; init; } = 100;
}

/// <summary><c>owlagents agent files</c>: cambios de fichero observados en la sesion.</summary>
public sealed record AgentFilesCommand : AgentCommand
{
    public required string Session { get; init; }

    public long AfterSeq { get; init; }
}

/// <summary>
/// Base de <c>owlagents mcp-profile</c>: perfiles de MCP por proyecto y CLI. A diferencia del resto
/// del CLI, estos comandos no hablan con OwlAgents.Api: leen el catalogo y escriben ficheros de
/// configuracion de esta maquina.
/// </summary>
public abstract record McpProfileCommand : OwlCommand
{
    /// <summary>Clientes sobre los que operar. Vacio = los que declare el perfil.</summary>
    public IReadOnlyList<string> Clients { get; init; } = [];
}

/// <summary><c>owlagents mcp-profile list</c>.</summary>
public sealed record McpProfileListCommand : McpProfileCommand;

/// <summary><c>owlagents mcp-profile status</c>: perfil contra lo que hay en disco.</summary>
public sealed record McpProfileStatusCommand : McpProfileCommand
{
    public required string Profile { get; init; }
}

/// <summary><c>owlagents mcp-profile apply</c>.</summary>
public sealed record McpProfileApplyCommand : McpProfileCommand
{
    public required string Profile { get; init; }

    /// <summary>Calcula el plan y no escribe nada.</summary>
    public bool DryRun { get; init; }
}
