using System.Globalization;
using System.Text;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Infrastructure;

// Resumen humano de cada operacion de agente. El CLI lo imprime y el servidor MCP lo manda como
// bloque de texto junto al contenido estructurado, de modo que las dos superficies dicen lo mismo.
// Una cabecera con la respuesta y el detalle debajo, tabulado, sin adornos: legible y cortable con
// un script.
public static class OwlSummary
{
    public static string Describe(AgentProvidersResult result)
    {
        if (result.Count == 0)
        {
            return "0 proveedores registrados en el runtime";
        }

        var text = new StringBuilder();
        foreach (var provider in result.Providers)
        {
            var thinking = provider.ThinkingLevels.Count > 0
                ? string.Join("/", provider.ThinkingLevels)
                : "(sin niveles)";
            var id = provider.AgentProviderTypeID?.ToString(CultureInfo.InvariantCulture) ?? "sin catalogo";
            text.Append(CultureInfo.InvariantCulture,
                $"{provider.ProviderKey}\t#{id}\tthinking: {thinking}\t{Capabilities(provider)}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} proveedores");
        return text.ToString();
    }

    public static string Describe(AgentMachinesResult result)
    {
        var text = new StringBuilder();
        if (result.Host is { } host)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"host {host.MachineName}\t{host.UserDomain}\\{host.UserName}\t{host.UserProfile}\n");
        }

        if (result.Count == 0)
        {
            return text.Append("0 maquinas registradas en owl.AgentMachine").ToString();
        }

        foreach (var machine in result.Machines)
        {
            var presence = machine.IsOnline
                ? machine.RuntimeAvailable ? "online" : "online (sin runtime)"
                : "offline";
            var local = string.Equals(machine.MachineId, result.LocalMachineId, StringComparison.OrdinalIgnoreCase)
                ? "\t(local)"
                : "";
            text.Append(CultureInfo.InvariantCulture,
                $"{machine.MachineId}\t{presence}\t{machine.DisplayName}{local}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} maquinas");
        if (result.Host is not null && result.LocalMachineId is null)
        {
            text.Append("; este host no esta registrado, hace falta machineId para arrancar");
        }

        return text.ToString();
    }

    public static string Describe(AgentWorkspacesResult result)
    {
        if (result.Count == 0)
        {
            return "0 workspaces en owl.AgentWorkspace (arranca con --repo si AllowRawPaths sigue activo)";
        }

        var text = new StringBuilder();
        foreach (var workspace in result.Workspaces)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{workspace.WorkspaceId}\t{workspace.RootPath}\t{workspace.Name}");
            if (!workspace.IsEnabled)
            {
                text.Append("\t[deshabilitado]");
            }

            if (workspace.AllowedProviders is { Length: > 0 } providers)
            {
                text.Append(CultureInfo.InvariantCulture, $"\t[solo {providers}]");
            }

            text.Append('\n');
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} workspaces");
        return text.ToString();
    }

    public static string Describe(AgentModelsResult result)
    {
        if (result.Count == 0)
        {
            return $"0 modelos para el proveedor '{result.Provider}'";
        }

        var text = new StringBuilder();
        foreach (var model in result.Models)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{model.LlmTypeID}\t{model.Name}\t{model.ModelId ?? "(sin modelId)"}\t{model.ThinkingOptions ?? "(sin niveles)"}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} modelos de {result.Provider}");
        return text.ToString();
    }

    public static string Describe(AgentListResult result)
    {
        if (result.Count == 0)
        {
            return "0 agentes configurados en owl.Agent";
        }

        var text = new StringBuilder();
        foreach (var agent in result.Agents)
        {
            var provider = agent.Provider is { Length: > 0 } key ? key : "(sin proveedor)";
            var model = agent.ModelId ?? "(sin modelId)";
            var thinking = agent.ThinkingOptions.Count > 0
                ? string.Join(",", agent.ThinkingOptions)
                : "(sin niveles)";
            var defaultThinking = agent.DefaultThinking is { Length: > 0 } level
                ? level
                : "high (por defecto)";
            text.Append(CultureInfo.InvariantCulture,
                $"{agent.AgentConfigID}\t{agent.Name}\t{provider}\t{model}\t#{agent.LlmTypeID}\t{thinking}\t{defaultThinking}");

            if (result.IncludePrompts)
            {
                var prompts = agent.Prompts.Count > 0
                    ? string.Join(", ", agent.Prompts.Select(prompt => prompt.Name))
                    : "(sin prompts)";
                text.Append(CultureInfo.InvariantCulture, $"\t{prompts}");
            }

            text.Append('\n');
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} agentes de owl.Agent");
        return text.ToString();
    }

    public static string Describe(AgentSessionConfigListResult result)
    {
        if (result.Count == 0)
        {
            return result.DevOnly
                ? "0 presets de desarrollo en owl.AgentSessionConfig"
                : "0 presets en owl.AgentSessionConfig";
        }

        var text = new StringBuilder();
        foreach (var config in result.SessionConfigs)
        {
            var prompt = config.PromptName is { Length: > 0 } name ? name : "(sin prompt)";
            var status = config.TicketStatus is { Length: > 0 } value ? value : "(sin estado)";
            var dev = config.IsDevSession ? "dev" : "-";
            text.Append(CultureInfo.InvariantCulture,
                $"{config.AgentSessionConfigID}\t{config.Name}\t{config.AgentName}\t{prompt}\t{status}\t{dev}\n");
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} presets de owl.AgentSessionConfig");
        return text.ToString();
    }

    public static string Describe(AgentPromptListResult result)
    {
        if (result.Count == 0)
        {
            return "0 prompts en owl.Prompt";
        }

        var text = new StringBuilder();
        foreach (var prompt in result.Prompts)
        {
            var name = prompt.Name is { Length: > 0 } value ? value : "(sin nombre)";
            text.Append(CultureInfo.InvariantCulture,
                $"{prompt.PromptID}\t{name}\t{prompt.Length} car.\t{prompt.FirstLine}\n");
        }

        // El texto entero va detras del listado: asi una sola fila se lee de un vistazo y un
        // catalogo con --with-value sigue empezando por el indice.
        if (result.IncludeValue)
        {
            foreach (var prompt in result.Prompts.Where(prompt => prompt.Value is { Length: > 0 }))
            {
                text.Append(CultureInfo.InvariantCulture, $"\n--- {prompt.PromptID} {prompt.Name} ---\n");
                text.Append(prompt.Value).Append('\n');
            }
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} prompts de owl.Prompt");
        return text.ToString();
    }

    public static string Describe(AgentPromptSaveResult result)
    {
        var verb = result.Created ? "creado" : "actualizado";
        var name = result.Prompt.Name is { Length: > 0 } value ? value : "(sin nombre)";
        return string.Create(CultureInfo.InvariantCulture,
            $"Prompt {result.Prompt.PromptID} {verb}: {name} ({result.Prompt.Length} car.)");
    }

    public static string Describe(AgentSessionListResult result)
    {
        if (result.Count == 0)
        {
            return result.IncludeCompleted
                ? "0 sesiones"
                : "0 sesiones vivas (usa --include-completed para ver las terminadas)";
        }

        var text = new StringBuilder();
        foreach (var session in result.Sessions)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{session.InternalSessionId}\t{session.Provider}\t{session.Status}\t{Where(session)}");
            if (session.Title is { Length: > 0 } title)
            {
                text.Append(CultureInfo.InvariantCulture, $"\t{title}");
            }

            text.Append('\n');
        }

        text.Append(CultureInfo.InvariantCulture, $"{result.Count} sesiones");
        if (result.Truncated)
        {
            text.Append(CultureInfo.InvariantCulture, $" de {result.Total} (mas recientes; sube --limit)");
        }

        if (!result.IncludeCompleted)
        {
            text.Append(" (terminadas excluidas)");
        }

        return text.ToString();
    }

    public static string Describe(AgentStartResult result)
    {
        var session = result.Session;
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture,
                $"session {session.InternalSessionId}\t{session.Provider}\t{session.Status}\ton {result.Destination}");

        if (result.StartTimedOut)
        {
            // Arranque lento, no arranque fallido: el handle sirve igual y la espera sigue valiendo.
            text.Append("\tarranque sin confirmar en 20s (la sesion sigue viva)");
        }

        AppendTurn(text, result.Messages, result.Waited, result.TimedOut, session);
        AppendContinuation(text, result.HasMore, result.LastSeq);
        return text.ToString();
    }

    public static string Describe(AgentPoolStartResult result)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture,
                $"pool {result.PoolId}\tstarted {result.StartedCount}\trunning {result.RunningCount}\tfailed {result.FailedCount}");
        foreach (var member in result.Members)
        {
            if (member.Start is { } start)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"\n{member.MemberId}\t{start.Session.InternalSessionId}\t{start.Session.Status}\tlastSeq {start.LastSeq}");
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"\n{member.MemberId}\tERROR\t{member.Error ?? "unknown error"}");
            }
        }

        return text.ToString();
    }

    public static string Describe(AgentTurnResult result)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture,
                $"session {result.InternalSessionId}\t{result.Session?.Status.ToString() ?? "?"}");

        AppendTurn(text, result.Messages, result.Waited, result.TimedOut, result.Session);
        AppendContinuation(text, result.HasMore, result.LastSeq);
        return text.ToString();
    }

    public static string Describe(AgentOutputResult result)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture,
                $"session {result.InternalSessionId}\t{result.Session?.Status.ToString() ?? "?"}\tlastSeq {result.LastSeq}");

        if (result.Usage is { } usage && usage.ContextPercent is { } percent)
        {
            text.Append(CultureInfo.InvariantCulture, $"\tcontexto {percent:0.#}%");
        }

        if (result.WaitingForInput)
        {
            text.Append("\nwaitingForInput: el turno sigue vivo. Responde con owl_agent_answer y vuelve a esperar; no es Idle ni fin de turno.");
            foreach (var question in result.PendingQuestions ?? [])
                text.Append(CultureInfo.InvariantCulture, $"\nquestion {question.QuestionRequestId}\t{question.Provider}\t{question.Method}");
        }

        AppendTurn(text, result.Messages, result.Waited && !result.WaitingForInput, result.TimedOut, result.Session);
        AppendContinuation(text, result.HasMore, result.LastSeq);
        return text.ToString();
    }

    private static void AppendContinuation(StringBuilder text, bool hasMore, long cursor)
    {
        if (hasMore) text.Append(CultureInfo.InvariantCulture,
            $"\nSalida parcial: continua con owl_agent_output / output --after-seq {cursor}; el cursor no salta filas pendientes.");
    }

    public static string Describe(AgentQuestionsResult result)
    {
        if (result.Count == 0) return $"session {result.InternalSessionId}\t0 preguntas nativas";
        var text = new StringBuilder();
        foreach (var question in result.Questions)
            text.Append(CultureInfo.InvariantCulture,
                $"{question.QuestionRequestId}\t{question.State}\t{question.Provider}\t{question.Method}\n");
        text.Append(CultureInfo.InvariantCulture, $"{result.Count} preguntas");
        if (result.WaitingForInput) text.Append("; waitingForInput, el turno no ha terminado");
        return text.ToString();
    }

    public static string Describe(AgentQuestionAnswerResult result)
    {
        var text = $"session {result.InternalSessionId}\tquestion {result.QuestionRequestId}\t{result.State}\tapplied={result.Applied}\treplayable={result.Replayable}";
        if (!string.IsNullOrWhiteSpace(result.Code)) text += $"\t{result.Code}";
        if (!string.IsNullOrWhiteSpace(result.Note)) text += $"\n{result.Note}";
        return text;
    }

    public static string Describe(AgentPoolWaitResult result)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture,
                $"pool {result.PoolId}\tready {result.ReadyCount}\tpending {result.PendingCount}");
        if (result.TimedOut)
        {
            text.Append("\nla espera se agoto; repite wait-any con pending");
        }

        foreach (var member in result.Ready)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nREADY {member.MemberId}\t{member.InternalSessionId}");
            if (member.Output is { } output)
            {
                text.Append('\n').Append(Describe(output));
            }
            else
            {
                text.Append(CultureInfo.InvariantCulture, $"\nERROR {member.Error ?? "unknown error"}");
            }
        }

        foreach (var member in result.Pending)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"\nPENDING {member.MemberId}\t{member.InternalSessionId}\tafterSeq {member.AfterSeq}");
        }

        return text.ToString();
    }

    public static string Describe(AgentStopResult result)
    {
        var status = result.Session?.Status;
        var text = $"session {result.InternalSessionId}\t{status?.ToString() ?? "?"}";

        // Idle o Running despues de un stop significa que el comando se acepto pero el manager aun
        // no lo ha llevado a cabo: decirlo evita leer "Idle" como "no hacia falta pararla".
        return status is AgentSessionStatus.Stopped or AgentSessionStatus.Completed
            or AgentSessionStatus.Failed or null
            ? text
            : text + "\nstop solicitado; el manager todavia no lo ha reflejado";
    }

    public static string Describe(AgentModelChangeResult result)
    {
        var session = result.Session;
        var model = session.LlmTypeID?.ToString(CultureInfo.InvariantCulture) ?? "(sin modelo)";
        return $"session {session.InternalSessionId}\tmodelo #{model}\tthinking {session.Thinking ?? "(default)"}" +
               "\n(el cambio aplica en el siguiente turno)";
    }

    public static string Describe(AgentUsageResult result)
    {
        var text = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"session {result.InternalSessionId}");

        if (result.Summary is { } summary)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"\tin {Tokens(summary.InputTokens)} out {Tokens(summary.OutputTokens)}\t{summary.Freshness}");
            if (summary.ContextPercent is { } percent)
            {
                text.Append(CultureInfo.InvariantCulture, $"\tcontexto {percent:0.#}%");
            }

            if (summary.CostUsd is { } cost)
            {
                text.Append(CultureInfo.InvariantCulture, $"\t{cost:0.####} USD");
            }
        }
        else
        {
            text.Append("\tsin uso reportado por el proveedor");
        }

        foreach (var entry in result.History)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"\n{entry.UsageId}\t{entry.Kind}\tin {Tokens(entry.InputTokens)} out {Tokens(entry.OutputTokens)}");
        }

        return text.ToString();
    }

    public static string Describe(AgentFileChangesResult result)
    {
        if (result.Count == 0)
        {
            return $"session {result.InternalSessionId}: 0 cambios de fichero";
        }

        var text = new StringBuilder();
        foreach (var change in result.Changes)
        {
            text.Append(CultureInfo.InvariantCulture, $"{change.Seq}\t{change.Kind}\t{change.Path}\n");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"{result.Count} cambios, lastSeq {result.LastSeq}");
        return text.ToString();
    }

    private static void AppendTurn(
        StringBuilder text,
        IReadOnlyList<AgentMessage> messages,
        bool waited,
        bool timedOut,
        AgentSessionData? session)
    {
        if (timedOut)
        {
            // El handle es lo unico que no se puede recuperar de otra forma: sale siempre, tambien
            // cuando la espera se agota.
            text.Append("\nla espera se agoto; la sesion sigue viva, reanuda con: owlagents agent output --session ")
                .Append(session?.InternalSessionId ?? "<id>")
                .Append(" --follow");
        }

        if (session?.Status == AgentSessionStatus.Failed && session.StatusReason is { Length: > 0 } reason)
        {
            text.Append(CultureInfo.InvariantCulture, $"\nfallo: {reason}");
        }

        var rendered = AgentTranscript.Render(messages);
        if (rendered.Length > 0)
        {
            text.Append('\n').Append(rendered);
        }
        else if (waited && !timedOut)
        {
            text.Append("\n(sin salida en este turno)");
        }
    }

    public static string Describe(McpProfileListResult result)
    {
        if (result.Count == 0)
        {
            return $"0 perfiles en {result.CatalogPath}";
        }

        var text = new StringBuilder();
        foreach (var profile in result.Profiles)
        {
            var clients = profile.Clients.Count == 0
                ? "(sin clientes)"
                : string.Join(" ", profile.Clients.Select(client => $"{client.Client}:{client.Count}"));
            text.Append(CultureInfo.InvariantCulture,
                $"{profile.Name}\t{profile.Project}\t{clients}\t{profile.Description}\n");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"{result.Count} perfiles, {result.Servers.Count} servidores en catalogo ({result.CatalogPath})");
        return text.ToString();
    }

    public static string Describe(McpProfileStatusResult result)
    {
        var text = new StringBuilder();
        foreach (var file in result.Files)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{file.Client}\t{file.Action}\t{file.Path}\t{file.Detail}\n");
        }

        var tail = result.Matches
            ? $"{result.Profile}: el disco ya coincide en {result.Files.Count} ficheros"
            : $"{result.Profile}: {result.PendingCount} de {result.Files.Count} ficheros por aplicar";
        text.Append(tail);
        return text.ToString();
    }

    public static string Describe(McpProfileApplyResult result)
    {
        var text = new StringBuilder();
        foreach (var file in result.Files)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"{file.Client}\t{file.Action}\t{file.Path}\t{file.Detail}\n");
        }

        var mode = result.DryRun ? " (dryRun: no se escribio nada)" : "";
        text.Append(CultureInfo.InvariantCulture,
            $"{result.Profile} en {result.ProjectPath}: {result.WrittenCount} ficheros escritos, {result.UnchangedCount} sin cambios, clientes {string.Join("/", result.Clients)}{mode}");
        return text.ToString();
    }

    private static string Capabilities(AgentProviderInfo provider)
    {
        var flags = new List<string>();
        if (provider.SupportsResume) flags.Add("resume");
        if (provider.SupportsSteering) flags.Add("steer");
        if (provider.SupportsFollowUp) flags.Add("followUp");
        if (provider.SupportsImages) flags.Add("images");
        if (provider.SupportsFileChanges) flags.Add("files");
        if (provider.SupportsUsageReporting) flags.Add("usage");
        if (provider.SupportsManualCompaction) flags.Add("compact");
        if (provider.SupportsSessionListing) flags.Add("native");
        return flags.Count == 0 ? "(sin capacidades declaradas)" : string.Join(" ", flags);
    }

    private static string Where(AgentSessionData session)
    {
        if (session.WorkspaceId is { Length: > 0 } workspace)
        {
            return $"workspace:{workspace}";
        }

        return session.Worktree is { Length: > 0 } worktree ? worktree : session.Repo;
    }

    private static string Tokens(long? value) =>
        value?.ToString(CultureInfo.InvariantCulture) ?? "?";
}
