using OwlAgents.Core.Models;
using System.Globalization;

namespace OwlAgents.Cli;

/// <summary>
/// Pure parser of the <c>owl</c> command line. Kept apart from the process so the accepted contract
/// (commands, flags and rejections) is testable without opening a connection to OwlAgents or calling
/// OwlAgents.Api. It never reads files or stdin either: <c>--prompt-file</c> and <c>--prompt-stdin</c>
/// are recorded as intent and resolved by the runner.
/// </summary>
public static partial class OwlCommandLine
{
    public const string Usage = """
        owlagents - Sesiones OwlAgents y auditoria local de Claude, Codex y Pi.

        Uso:
          owlagents agent providers [--json]
          owlagents agent workspaces [--json]
          owlagents agent machines [--json]
          owlagents agent models --provider <clave> [--json]
          owlagents agent list [--no-prompts] [--json]
          owlagents agent session-configs [--dev-only] [--json]
          owlagents agent prompts [--id <n>] [--with-value] [--json]
          owlagents agent prompt-create --name <texto> (--value <texto> | --value-file <ruta> | --value-stdin)
                                  [--json]
          owlagents agent prompt-update --id <n> [--name <texto>]
                                  [--value <texto> | --value-file <ruta> | --value-stdin] [--json]
          owlagents agent sessions [--include-completed] [--machine <id>] [--workspace <id> | --unassigned] [--limit <1-200>] [--offset <n>] [--with-content] [--json]
          owlagents agent start (--agent <nombre|id> | --session-config <nombre|id>) [--thinking <nivel>]
                          (--workspace <id> [--path <rel>] | --repo <ruta> [--worktree <ruta>])
                          [--prompt <texto> | --prompt-file <ruta> | --prompt-stdin]
                          [--title <texto>] [--machine <id>] [--idempotency-key <clave>]
                          [--task-id <id> [--on-conflict reject|resume|replace]]
                          [--ref-type <tipo> --ref-id <id>] [--wait [segundos]] [--stream <s>] [--json]
          owlagents agent resume --session <id> (--message <texto> | --message-file <ruta> | --message-stdin)
                                   [--idempotency-key <clave>] [--wait [segundos]] [--json]
          owlagents agent send --session <id> (--message <texto> | --message-file <ruta> | --message-stdin)
                         [--kind auto|turn|steer|followUp] [--idempotency-key <clave>]
                         [--wait [segundos]] [--stream <s>] [--json]
          owlagents agent output --session <id> [--after-seq <n>] [--max-lines <n>] [--stream <s>]
                           [--follow] [--wait [segundos]] [--json]
          owlagents agent stop --session <id> [--json]
          owlagents agent model --session <id> --model <id|nombre> [--thinking <nivel>] [--json]
          owlagents agent usage --session <id> [--after-id <n>] [--limit <n>] [--json]
          owlagents agent files --session <id> [--after-seq <n>] [--json]
          owlagents mcp-profile list [--json]
          owlagents mcp-profile status --profile <nombre> [--client <cli>]... [--json]
          owlagents mcp-profile apply --profile <nombre> [--client <cli>]... [--dry-run] [--json]
          owlagents audit sessions [filtros] [--limit <1-1000>] [--offset <n>] [--json]
          owlagents audit show --session <id> [--limit <1-1000>] [--offset <n>] [--json]
          owlagents audit search [filtros] [--limit <1-1000>] [--offset <n>] [--json]
          owlagents audit stats [filtros] [--json]
          owlagents help

        agent
          Gobierna el motor de sesiones de agente de OwlAgents.Api (claude, codex, pi, grok). A
          diferencia de los comandos de ticket, estos NO leen OwlAgents directamente: hablan con la API
          en OWLAGENTS_API_URL, que es quien tiene los CLI de los proveedores y sus credenciales.

        agent list
          Lista las configuraciones de owl.Agent, resueltas contra el catalogo: el nombre de la fila
          es lo que pide agent start en --agent, y el proveedor, el ModelId y los niveles de
          thinking salen de ahi. La ultima columna es el thinking por defecto del agente.
          --no-prompts         No consulta los prompts asignados en owl.AgentPrompt (una llamada
                               menos por agente).

        agent session-configs
          Lista los presets de owl.AgentSessionConfig: nombre, agente, prompt, estado de ticket y si
          el preset es de desarrollo. El nombre de la fila, o su id, es lo que pide agent start en
          --session-config.
          --dev-only           Solo los presets marcados como sesion de desarrollo (parte the issue tracker).

        agent prompts
          Lista la biblioteca de owl.Prompt: id, nombre, tamano y primera linea. Un prompt es solo
          nombre y texto; no tiene tipo ni proveedor, asi que cualquiera vale para cualquier agente.
          --id <n>             Solo esa fila, con su texto entero.
          --with-value         El texto entero de TODAS las filas (la salida se dispara).

        agent prompt-create
          Alta en owl.Prompt. El texto se guarda literal: {{TASK}} y demas marcadores los resuelve
          quien arranque la sesion.
          --name <texto>       Nombre de la plantilla (max 100).
          --value <texto> | --value-file <ruta> | --value-stdin
                               Texto de la plantilla; una sola fuente.

        agent prompt-update
          Edita una fila existente. Lo que no se pasa conserva lo guardado, asi que se puede
          renombrar sin reenviar el cuerpo. El texto se reemplaza entero: no hay edicion parcial.
          --id <n>             Fila de owl.Prompt a editar.
          --name <texto>       Nombre nuevo.
          --value <texto> | --value-file <ruta> | --value-stdin
                               Texto nuevo; una sola fuente.

        agent start
          --agent <nombre|id>  Configuracion de owl.Agent (owlagents agent list la lista). El
                               proveedor y el modelo salen de esa fila, no del comando, asi que no
                               se puede arrancar un modelo sin catalogar. Obligatorio salvo que
                               --session-config traiga el agente; con los dos gana --agent.
          --session-config <nombre|id>
                               Preset de owl.AgentSessionConfig (owlagents agent session-configs lo
                               lista). Aporta el agente y antepone su prompt al de la llamada, asi
                               que con un preset con prompt el prompt es opcional.
          --thinking <nivel>   Por defecto, el del agente; y si el agente no tiene, high. Se valida
                               contra los niveles del modelo del agente y falla en vez de bajar de
                               nivel por su cuenta.
          --machine <id>       Maquina donde correr. Con una sola se resuelve sola, y con varias
                               gana la que lleve el nombre de este PC (OWLAGENTS_MACHINE_ID lo
                               sustituye).

        agent start / send
          --workspace <id>     Workspace del catalogo owl.AgentWorkspace; --path acota dentro de el.
          --repo <ruta>        Ruta libre; solo la acepta la API con Agents:AllowRawPaths = true.
          --kind <k>           auto (default del backend), turn, steer o followUp.
          --task-id <id>       Agrupa reintentos de la misma tarea y detecta sesiones solapadas.
          --on-conflict <p>    reject (default), resume o replace. Requiere --task-id.
          --wait [segundos]    Espera al fin del turno y devuelve la respuesta. Sin valor usa
                               OWLAGENTS_WAIT_SECONDS. Ojo: en claude y grok el fin de turno es Idle.
          --stream <s>         agent (default al imprimir), reasoning, tool, files o all.

        agent model
          --model <id|nombre>  LlmTypeID numerico, o nombre de modelo DENTRO del proveedor que ya
                               tiene la sesion. El nombre suelto no basta a nivel global: grok-4.6
                               existe en grok y en pi.
          --thinking <nivel>   Se valida contra los niveles de ese modelo. Sin el, la sesion conserva
                               su nivel actual.

        agent models
          --provider <clave>   Proveedor cuyo catalogo de owl.LlmType se lista.

        agent output
          --after-seq <n>      Cursor: devuelve solo lo posterior a ese Seq.
          --follow             Imprime la salida segun llega en vez de esperar callada.

        mcp-profile
          Perfiles de MCP por proyecto y CLI declarados en mcp_profiles/profiles.yaml. No tocan
          OwlAgents.Api: leen el catalogo y escriben configuracion de nivel proyecto en esta maquina
          (.mcp.json para claude y pi, .claude/settings.local.json para la seleccion de claude,
          .codex/config.toml y .grok/config.toml para esos CLI). La configuracion de usuario se lee,
          nunca se escribe, y cada cliente recoge el cambio en su siguiente arranque.
          --profile <nombre>   Perfil del catalogo (mcp-profile list los enumera).
          --client <cli>       claude, codex, grok o pi. Repetible. Por defecto, los que declare el
                               perfil.
          --dry-run            Calcula el plan y no escribe nada.

        audit
          Lee JSONL locales en el perfil del usuario; no necesita OwlAgents.Api. Incluye sesiones
          nativas, archivados Codex y todas las ramas Pi. OWLAGENTS_AUDIT_HOME cambia el perfil local.
          Filtros: --provider claude|codex|pi, --session <id>, --cwd <subcadena>, --tool <nombre>,
                   --skill <nombre>, --ticket TASK-<numero>, --text <subcadena>, --from <ISO con zona>, --to <ISO con zona>,
                   --failures-only, --confidence exact|strong|heuristic,
                   --owl-managed, --internal-session-id <Owl session ID>.
          --tool busca sesiones/eventos que usaron esa herramienta. --skill usa atribuciones
          normalizadas; --ticket busca el ID completo en el texto del evento. Fechas inclusivas;
          cwd/text son subcadenas literales sin distinguir caso.
          sessions usa metadata; contadores detallados null (se calculan en show o al filtrar
          tool/skill/ticket/text/failures/confidence). stats cuenta eventos coincidentes, sin paginacion,
          e incluye recuentos por ticket.
          show acepta id nativo si es unico; usar el ID de
          audit sessions para distinguir subagentes/copias. limit=100 (show=200), offset=0.
          Skills son atribuciones con evidencia: invocacion, solicitud de lectura o mencion;
          no prueban cumplimiento. Resultados incluyen coverage; revisar diagnosticos de lectura.

        Flags comunes:
          --json               Devuelve el resultado estructurado en JSON en vez del resumen.
        """;

    public static OwlCommand Parse(IReadOnlyList<string> args)
    {
        var arguments = args ?? [];
        if (arguments.Count == 0)
        {
            return new HelpCommand();
        }

        var head = arguments[0].Trim();
        if (IsHelp(head))
        {
            return new HelpCommand();
        }

        return head.ToLowerInvariant() switch
        {
            "agent" => ParseAgent(arguments),
            "mcp-profile" => ParseMcpProfile(arguments),
            "audit" => AuditCommandLine.Parse(arguments),
            _ => throw new ArgumentException($"Unknown command '{head}'. Expected: agent, mcp-profile, audit.")
        };
    }

    private static OwlCommand ParseAgent(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 1)
        {
            throw new ArgumentException(
                "Missing agent subcommand. Expected: providers, workspaces, machines, models, list, session-configs, prompts, prompt-create, prompt-update, sessions, start, send, resume, output, stop, model, usage, files.");
        }

        var subcommand = arguments[1].Trim();
        if (IsHelp(subcommand))
        {
            return new HelpCommand();
        }

        var rest = arguments.Skip(2).ToArray();
        return subcommand.ToLowerInvariant() switch
        {
            "providers" => ParseAgentProviders(rest),
            "workspaces" => ParseAgentWorkspaces(rest),
            "machines" => ParseAgentMachines(rest),
            "models" => ParseAgentModels(rest),
            "list" => ParseAgentList(rest),
            "session-configs" => ParseAgentSessionConfigs(rest),
            "prompts" => ParseAgentPrompts(rest),
            "prompt-create" => ParseAgentPromptCreate(rest),
            "prompt-update" => ParseAgentPromptUpdate(rest),
            "sessions" => ParseAgentSessions(rest),
            "start" => ParseAgentStart(rest),
            "send" => ParseAgentSend(rest),
            "resume" => ParseAgentResume(rest),
            "output" => ParseAgentOutput(rest),
            "stop" => ParseAgentStop(rest),
            "model" => ParseAgentModel(rest),
            "usage" => ParseAgentUsage(rest),
            "files" => ParseAgentFiles(rest),
            _ => throw new ArgumentException(
                $"Unknown agent subcommand '{subcommand}'. Expected: providers, workspaces, machines, models, list, session-configs, prompts, prompt-create, prompt-update, sessions, start, send, resume, output, stop, model, usage, files.")
        };
    }

    private static OwlCommand ParseAgentStart(IReadOnlyList<string> args)
    {
        string? agent = null;
        string? sessionConfig = null;
        string? thinking = null;
        string? workspace = null;
        string? path = null;
        string? repo = null;
        string? worktree = null;
        string? prompt = null;
        string? promptFile = null;
        var promptStdin = false;
        string? title = null;
        string? machine = null;
        string? idempotencyKey = null;
        string? taskId = null;
        string? onConflict = null;
        string? refType = null;
        string? refId = null;
        string? stream = null;
        var wait = AgentWaitFlag.None;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--agent":
                    agent = ReadValue(args, ref index, "--agent");
                    break;
                case "--session-config":
                    sessionConfig = ReadValue(args, ref index, "--session-config");
                    break;
                case "--thinking":
                    thinking = ReadValue(args, ref index, "--thinking");
                    break;
                case "--workspace":
                    workspace = ReadValue(args, ref index, "--workspace");
                    break;
                case "--path":
                    path = ReadValue(args, ref index, "--path");
                    break;
                case "--repo":
                    repo = ReadValue(args, ref index, "--repo");
                    break;
                case "--worktree":
                    worktree = ReadValue(args, ref index, "--worktree");
                    break;
                case "--prompt":
                    prompt = ReadValue(args, ref index, "--prompt");
                    break;
                case "--prompt-file":
                    promptFile = ReadValue(args, ref index, "--prompt-file");
                    break;
                case "--prompt-stdin":
                    promptStdin = true;
                    break;
                case "--title":
                    title = ReadValue(args, ref index, "--title");
                    break;
                case "--machine":
                    machine = ReadValue(args, ref index, "--machine");
                    break;
                case "--idempotency-key":
                    idempotencyKey = ReadValue(args, ref index, "--idempotency-key");
                    break;
                case "--task-id":
                    taskId = ReadValue(args, ref index, "--task-id");
                    break;
                case "--on-conflict":
                    onConflict = ReadValue(args, ref index, "--on-conflict");
                    break;
                case "--ref-type":
                    refType = ReadValue(args, ref index, "--ref-type");
                    break;
                case "--ref-id":
                    refId = ReadValue(args, ref index, "--ref-id");
                    break;
                case "--stream":
                    stream = ReadValue(args, ref index, "--stream");
                    break;
                case "--wait":
                    wait = ReadWait(args, ref index);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent start");
            }
        }

        if (string.IsNullOrWhiteSpace(agent) && string.IsNullOrWhiteSpace(sessionConfig))
        {
            throw new ArgumentException(
                "agent start requires --agent <nombre|id> or --session-config <nombre|id>.");
        }

        // Con preset el prompt puede salir de su plantilla. Que el preset la tenga de verdad lo sabe
        // la API, no el parser: aqui solo se deja de exigirlo.
        var promptSources = new[] { prompt is not null, promptFile is not null, promptStdin }.Count(set => set);
        if (promptSources == 0 && string.IsNullOrWhiteSpace(sessionConfig))
        {
            throw new ArgumentException(
                "agent start requires a prompt: --prompt <texto>, --prompt-file <ruta> or --prompt-stdin.");
        }

        if (promptSources > 1)
        {
            throw new ArgumentException(
                "agent start accepts only one prompt source: --prompt, --prompt-file or --prompt-stdin.");
        }

        ValidateDestinationFlags(workspace, path, repo, worktree, "agent start");
        if ((refType is null) != (refId is null))
        {
            throw new ArgumentException("--ref-type and --ref-id go together.");
        }
        if (onConflict is not null && string.IsNullOrWhiteSpace(taskId))
        {
            throw new ArgumentException("--on-conflict requires --task-id.");
        }
        if (!string.IsNullOrWhiteSpace(taskId) && (refType is not null || refId is not null))
        {
            throw new ArgumentException("--task-id cannot be combined with --ref-type/--ref-id.");
        }

        return new AgentStartCommand
        {
            Agent = agent?.Trim(),
            SessionConfig = sessionConfig?.Trim(),
            Thinking = thinking?.Trim(),
            WorkspaceId = workspace?.Trim(),
            RelativePath = path?.Trim(),
            Repo = repo?.Trim(),
            Worktree = worktree?.Trim(),
            PromptText = prompt,
            PromptFile = promptFile?.Trim(),
            PromptFromStdin = promptStdin,
            Title = title?.Trim(),
            MachineId = machine?.Trim(),
            IdempotencyKey = idempotencyKey?.Trim(),
            TaskId = taskId?.Trim(),
            OnConflict = onConflict?.Trim(),
            RefType = refType?.Trim(),
            RefId = refId?.Trim(),
            Stream = stream?.Trim(),
            Wait = wait,
            Json = json
        };
    }

    private static OwlCommand ParseAgentResume(IReadOnlyList<string> args)
    {
        var parsed = (AgentSendCommand)ParseAgentSend(args);
        if (parsed.Kind is not null && !string.Equals(parsed.Kind, "turn", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("agent resume only supports turn, not steer or followUp.");
        return parsed with { ResumeOnly = true, Kind = "turn" };
    }
    private static OwlCommand ParseAgentSend(IReadOnlyList<string> args)
    {
        string? session = null;
        string? message = null;
        string? messageFile = null;
        var messageStdin = false;
        string? kind = null;
        string? idempotencyKey = null;
        string? stream = null;
        var wait = AgentWaitFlag.None;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--message":
                    message = ReadValue(args, ref index, "--message");
                    break;
                case "--message-file":
                    messageFile = ReadValue(args, ref index, "--message-file");
                    break;
                case "--message-stdin":
                    messageStdin = true;
                    break;
                case "--kind":
                    kind = ReadValue(args, ref index, "--kind");
                    break;
                case "--idempotency-key":
                    idempotencyKey = ReadValue(args, ref index, "--idempotency-key");
                    break;
                case "--stream":
                    stream = ReadValue(args, ref index, "--stream");
                    break;
                case "--wait":
                    wait = ReadWait(args, ref index);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent send");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent send requires --session <internalSessionId>.");
        }

        var sources = new[] { message is not null, messageFile is not null, messageStdin }.Count(set => set);
        if (sources == 0)
        {
            throw new ArgumentException(
                "agent send requires a message: --message <texto>, --message-file <ruta> or --message-stdin.");
        }

        if (sources > 1)
        {
            throw new ArgumentException(
                "agent send accepts only one message source: --message, --message-file or --message-stdin.");
        }

        return new AgentSendCommand
        {
            Session = session.Trim(),
            MessageText = message,
            MessageFile = messageFile?.Trim(),
            MessageFromStdin = messageStdin,
            Kind = kind?.Trim(),
            IdempotencyKey = idempotencyKey?.Trim(),
            Stream = stream?.Trim(),
            Wait = wait,
            Json = json
        };
    }

    private static OwlCommand ParseAgentOutput(IReadOnlyList<string> args)
    {
        string? session = null;
        long afterSeq = 0;
        var maxLines = 500;
        string? stream = null;
        var follow = false;
        var wait = AgentWaitFlag.None;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--after-seq":
                    afterSeq = ReadLong(args, ref index, "--after-seq", 0, long.MaxValue);
                    break;
                case "--max-lines":
                    maxLines = (int)ReadLong(args, ref index, "--max-lines", 1, 10_000);
                    break;
                case "--stream":
                    stream = ReadValue(args, ref index, "--stream");
                    break;
                case "--follow":
                    follow = true;
                    break;
                case "--wait":
                    wait = ReadWait(args, ref index);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent output");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent output requires --session <internalSessionId>.");
        }

        if (follow && json)
        {
            throw new ArgumentException(
                "--follow prints text as it arrives, so it cannot be combined with --json.");
        }

        return new AgentOutputCommand
        {
            Session = session.Trim(),
            AfterSeq = afterSeq,
            MaxLines = maxLines,
            Stream = stream?.Trim(),
            // Seguir la salida es esperar mostrandola: --follow implica esperar aunque no se escriba
            // --wait, que es lo que espera cualquiera que teclee "follow".
            Follow = follow,
            Wait = follow && !wait.Enabled ? new AgentWaitFlag(true) : wait,
            Json = json
        };
    }

    private static OwlCommand ParseAgentStop(IReadOnlyList<string> args)
    {
        string? session = null;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent stop");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent stop requires --session <internalSessionId>.");
        }

        return new AgentStopCommand { Session = session.Trim(), Json = json };
    }

    private static OwlCommand ParseAgentModel(IReadOnlyList<string> args)
    {
        string? session = null;
        string? model = null;
        string? thinking = null;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--model":
                    model = ReadValue(args, ref index, "--model");
                    break;
                case "--thinking":
                    thinking = ReadValue(args, ref index, "--thinking");
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent model");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent model requires --session <internalSessionId>.");
        }

        if (string.IsNullOrWhiteSpace(model))
        {
            throw new ArgumentException("agent model requires --model <id|nombre>.");
        }

        return new AgentModelCommand
        {
            Session = session.Trim(),
            Model = model.Trim(),
            Thinking = thinking?.Trim(),
            Json = json
        };
    }

    private static OwlCommand ParseAgentUsage(IReadOnlyList<string> args)
    {
        string? session = null;
        long afterId = 0;
        var limit = 100;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--after-id":
                    afterId = ReadLong(args, ref index, "--after-id", 0, long.MaxValue);
                    break;
                case "--limit":
                    limit = (int)ReadLong(args, ref index, "--limit", 1, 1_000);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent usage");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent usage requires --session <internalSessionId>.");
        }

        return new AgentUsageCommand
        {
            Session = session.Trim(),
            AfterId = afterId,
            Limit = limit,
            Json = json
        };
    }

    private static OwlCommand ParseAgentFiles(IReadOnlyList<string> args)
    {
        string? session = null;
        long afterSeq = 0;
        var json = false;

        for (var index = 0; index < args.Count; index++)
        {
            var argument = args[index];
            switch (Flag(argument))
            {
                case "--session":
                    session = ReadValue(args, ref index, "--session");
                    break;
                case "--after-seq":
                    afterSeq = ReadLong(args, ref index, "--after-seq", 0, long.MaxValue);
                    break;
                case "--json":
                    json = true;
                    break;
                default:
                    throw UnknownArgument(argument, "agent files");
            }
        }

        if (string.IsNullOrWhiteSpace(session))
        {
            throw new ArgumentException("agent files requires --session <internalSessionId>.");
        }

        return new AgentFilesCommand { Session = session.Trim(), AfterSeq = afterSeq, Json = json };
    }

    private static void ValidateDestinationFlags(
        string? workspace, string? path, string? repo, string? worktree, string command)
    {
        var hasWorkspace = !string.IsNullOrWhiteSpace(workspace);
        var hasRawPath = !string.IsNullOrWhiteSpace(repo) || !string.IsNullOrWhiteSpace(worktree);

        if (hasWorkspace && hasRawPath)
        {
            throw new ArgumentException(
                $"{command} accepts --workspace or --repo/--worktree, not both.");
        }

        if (!hasWorkspace && !hasRawPath)
        {
            throw new ArgumentException(
                $"{command} requires a destination: --workspace <id> [--path <rel>] or --repo <ruta>.");
        }

        if (!hasWorkspace && !string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("--path belongs to --workspace; with --repo pass the full path.");
        }
    }

    private static string Flag(string argument) => argument.Trim().ToLowerInvariant();

    private static bool IsHelp(string argument) =>
        Flag(argument) is "help" or "--help" or "-h" or "-?" or "/?";

    private static string ReadValue(IReadOnlyList<string> args, ref int index, string flag)
    {
        if (index + 1 >= args.Count)
        {
            throw new ArgumentException($"{flag} requires a value.");
        }

        index++;
        return args[index];
    }

    private static long ReadLong(
        IReadOnlyList<string> args, ref int index, string flag, long minimum, long maximum)
    {
        var raw = ReadValue(args, ref index, flag);
        if (!long.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ||
            value < minimum || value > maximum)
        {
            throw new ArgumentException($"{flag} must be an integer from {minimum} to {maximum}. Got '{raw}'.");
        }

        return value;
    }

    /// <summary>
    /// <c>--wait</c> lleva segundos opcionales. Sin valor -o seguido de otro flag- se usa el default
    /// de configuracion, para que <c>--wait --json</c> no se coma el <c>--json</c> como duracion.
    /// </summary>
    private static AgentWaitFlag ReadWait(IReadOnlyList<string> args, ref int index)
    {
        if (index + 1 >= args.Count || args[index + 1].TrimStart().StartsWith('-'))
        {
            return new AgentWaitFlag(true);
        }

        var raw = args[index + 1].Trim();
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            // Un valor no numerico detras de --wait es casi siempre el argumento del comando
            // siguiente, no una duracion: se deja pasar en vez de romper la linea.
            return new AgentWaitFlag(true);
        }

        if (seconds is < 5 or > 7200)
        {
            throw new ArgumentException($"--wait must be a number of seconds from 5 to 7200. Got '{raw}'.");
        }

        index++;
        return new AgentWaitFlag(true, seconds);
    }

    private static ArgumentException UnknownArgument(string argument, string command) =>
        new($"Unknown argument '{argument}' for '{command}'.");
}
