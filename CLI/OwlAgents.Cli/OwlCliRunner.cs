using System.Text.Json;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Cli;

/// <summary>
/// Executes one parsed command and writes its result. Exit codes: 0 success, 1 the operation failed
/// (OwlAgents.Api unreachable, agent turn failed or timed out) and 2 the
/// command line was rejected, so a script can tell a typo from a real failure.
/// </summary>
public sealed class OwlCliRunner(
    OwlAgentService agents,
    McpProfileService profiles,
    OwlOptions options,
    TextWriter output,
    TextWriter error,
    TextReader input)
{
    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public async Task<int> RunAsync(OwlCommand command, CancellationToken cancellationToken = default)
    {
        try
        {
            switch (command)
            {
                case HelpCommand:
                    output.WriteLine(OwlCommandLine.Usage);
                    return 0;

                case AgentProvidersCommand providers:
                {
                    var result = await agents.GetProvidersAsync(cancellationToken);
                    Write(providers, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentWorkspacesCommand workspaces:
                {
                    var result = await agents.GetWorkspacesAsync(cancellationToken);
                    Write(workspaces, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentMachinesCommand machines:
                {
                    var result = await agents.GetMachinesAsync(cancellationToken);
                    Write(machines, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentModelsCommand models:
                {
                    var result = await agents.GetModelsAsync(models.Provider, cancellationToken);
                    Write(models, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentListCommand agentList:
                {
                    var result = await agents.GetAgentListAsync(
                        agentList.IncludePrompts, cancellationToken);
                    Write(agentList, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentSessionConfigsCommand sessionConfigs:
                {
                    var result = await agents.GetSessionConfigsAsync(
                        sessionConfigs.DevOnly, cancellationToken);
                    Write(sessionConfigs, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentPromptsCommand prompts:
                {
                    var result = await agents.GetPromptsAsync(
                        prompts.PromptId, prompts.IncludeValue, cancellationToken);
                    Write(prompts, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentPromptCreateCommand promptCreate:
                {
                    var value = await ReadTextAsync(
                        promptCreate.ValueText, promptCreate.ValueFile, promptCreate.ValueFromStdin,
                        "prompt value", cancellationToken);
                    var result = await agents.CreatePromptAsync(promptCreate.Name, value, cancellationToken);
                    Write(promptCreate, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentPromptUpdateCommand promptUpdate:
                {
                    // Sin fuente de texto la edicion es solo el nombre: no se lee stdin ni fichero.
                    var value = promptUpdate.ValueText is null && promptUpdate.ValueFile is null
                        && !promptUpdate.ValueFromStdin
                        ? null
                        : await ReadTextAsync(
                            promptUpdate.ValueText, promptUpdate.ValueFile, promptUpdate.ValueFromStdin,
                            "prompt value", cancellationToken);
                    var result = await agents.UpdatePromptAsync(
                        promptUpdate.PromptId, promptUpdate.Name, value, cancellationToken);
                    Write(promptUpdate, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentSessionsCommand sessions:
                {
                    var result = await agents.GetSessionsAsync(
                        sessions.IncludeCompleted, sessions.MachineId, cancellationToken, sessions.Limit,
                        sessions.WorkspaceId, sessions.Offset, sessions.OnlyUnassigned, sessions.IncludeContent);
                    Write(sessions, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentStartCommand start:
                    return await RunStartAsync(start, cancellationToken);

                case AgentSendCommand send:
                    return await RunSendAsync(send, cancellationToken);

                case AgentOutputCommand outputCommand:
                    return await RunOutputAsync(outputCommand, cancellationToken);

                case AgentStopCommand stop:
                {
                    var result = await agents.StopAsync(stop.Session, cancellationToken);
                    Write(stop, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentModelCommand model:
                {
                    var result = await agents.UpdateModelAsync(
                        model.Session, model.Model, model.Thinking, cancellationToken);
                    Write(model, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentUsageCommand usage:
                {
                    var result = await agents.GetUsageAsync(
                        usage.Session, usage.AfterId, usage.Limit, cancellationToken);
                    Write(usage, result, OwlSummary.Describe(result));
                    return 0;
                }

                case AgentFilesCommand files:
                {
                    var result = await agents.GetFileChangesAsync(
                        files.Session, files.AfterSeq, cancellationToken);
                    Write(files, result, OwlSummary.Describe(result));
                    return 0;
                }

                case McpProfileListCommand profileList:
                {
                    var result = profiles.List();
                    Write(profileList, result, OwlSummary.Describe(result));
                    return 0;
                }

                case McpProfileStatusCommand profileStatus:
                {
                    var result = profiles.Status(profileStatus.Profile, profileStatus.Clients);
                    Write(profileStatus, result, OwlSummary.Describe(result));
                    // Un status con ficheros por aplicar no es un fallo del comando, pero un script
                    // que lo encadene quiere enterarse sin volver a parsear la salida.
                    return result.Matches ? 0 : 1;
                }

                case McpProfileApplyCommand profileApply:
                {
                    var result = profiles.Apply(
                        profileApply.Profile, profileApply.Clients, profileApply.DryRun);
                    Write(profileApply, result, OwlSummary.Describe(result));
                    return 0;
                }

                default:
                    throw new ArgumentException($"Unsupported command '{command.GetType().Name}'.");
            }
        }
        catch (Exception exception) when (exception is ArgumentException)
        {
            error.WriteLine(exception.Message);
            return 2;
        }
        catch (Exception exception)
        {
            error.WriteLine(exception.Message);
            return 1;
        }
    }

    private async Task<int> RunStartAsync(AgentStartCommand start, CancellationToken cancellationToken)
    {
        // Sin ninguna fuente de prompt el arranque va con preset: el texto sale de su plantilla y
        // pedirlo aqui obligaria a repetirla en la linea de comandos.
        var prompt = start.PromptText is null && start.PromptFile is null && !start.PromptFromStdin
            ? null
            : await ReadTextAsync(
                start.PromptText, start.PromptFile, start.PromptFromStdin, "prompt", cancellationToken);

        var result = await agents.StartAsync(
            new AgentStartRequest
            {
                Agent = start.Agent,
                SessionConfig = start.SessionConfig,
                Destination = new AgentDestination(
                    start.WorkspaceId, start.RelativePath, start.Repo, start.Worktree),
                Prompt = prompt,
                Thinking = start.Thinking,
                Title = start.Title,
                MachineId = start.MachineId,
                IdempotencyKey = start.IdempotencyKey,
                TaskId = start.TaskId,
                OnConflict = start.OnConflict,
                ExternalRefType = start.RefType,
                ExternalRefId = start.RefId,
                Wait = Wait(start.Wait, start.Stream)
            },
            onDelta: null,
            cancellationToken);

        Write(start, result, OwlSummary.Describe(result));
        return ExitCodeFor(result.Session, result.TimedOut);
    }

    private async Task<int> RunSendAsync(AgentSendCommand send, CancellationToken cancellationToken)
    {
        var message = await ReadTextAsync(
            send.MessageText, send.MessageFile, send.MessageFromStdin, "message", cancellationToken);

        var request = new AgentSendRequest
        {
            InternalSessionId = send.Session, Message = message, Kind = send.Kind,
            IdempotencyKey = send.IdempotencyKey, Wait = Wait(send.Wait, send.Stream)
        };
        var result = send.ResumeOnly
            ? await agents.ResumeAsync(request, onDelta: null, cancellationToken)
            : await agents.SendAsync(request, onDelta: null, cancellationToken);

        Write(send, result, OwlSummary.Describe(result));
        return ExitCodeFor(result.Session, result.TimedOut);
    }

    private async Task<int> RunOutputAsync(AgentOutputCommand command, CancellationToken cancellationToken)
    {
        // Con --follow el texto sale segun llega y el resumen final solo cierra con el estado: repetir
        // el transcript completo debajo duplicaria todo lo ya impreso.
        var follow = command.Follow ? WriteDelta : (Action<string>?)null;

        var result = await agents.GetOutputAsync(
            new AgentOutputRequest
            {
                InternalSessionId = command.Session,
                AfterSeq = command.AfterSeq,
                MaxLines = command.MaxLines,
                Stream = Stream(command.Stream),
                RequireProgress = command.Follow,
                Wait = Wait(command.Wait, command.Stream)
            },
            follow,
            cancellationToken);

        if (command.Follow)
        {
            // El texto ya salio segun llegaba: repetir el transcript debajo lo duplicaria. Waited
            // solo se conserva cuando no llego nada, que es cuando el resumen tiene que decirlo.
            output.WriteLine();
            output.WriteLine(OwlSummary.Describe(
                result with { Messages = [], Waited = result.Messages.Count == 0 }));
        }
        else
        {
            Write(command, result, OwlSummary.Describe(result));
        }

        return ExitCodeFor(result.Session, result.TimedOut);
    }

    private void WriteDelta(string text)
    {
        output.Write(text);
        output.Flush();
    }

    /// <summary>
    /// Un turno que acaba en <c>Failed</c>, o una espera agotada, no son exito: el script que llame
    /// a owl tiene que poder pararse sin leer el texto.
    /// </summary>
    private static int ExitCodeFor(AgentSessionData? session, bool timedOut) =>
        timedOut || session?.Status == AgentSessionStatus.Failed ? 1 : 0;

    private AgentWaitOptions Wait(AgentWaitFlag flag, string? stream) => flag.Enabled
        ? new AgentWaitOptions(
            flag.Seconds is { } seconds ? TimeSpan.FromSeconds(seconds) : options.AgentWaitTimeout,
            Stream(stream))
        : new AgentWaitOptions(null, Stream(stream));

    /// <summary>
    /// Sin <c>--stream</c> se imprime solo la respuesta del agente. Sin este default la salida
    /// mezcla el prompt reenviado y el razonamiento con la respuesta, y leerla cuesta mas que
    /// haberla pedido; <c>--stream all</c> la trae entera.
    /// </summary>
    private static string Stream(string? stream) =>
        string.IsNullOrWhiteSpace(stream) ? AgentTranscript.DefaultStream : stream.Trim();

    /// <summary>
    /// Resuelve el texto de un prompt o de un mensaje. El parser solo guarda la intencion: leer el
    /// fichero o stdin es E/S y vive aqui, donde puede fallar con un codigo de salida.
    /// </summary>
    private async Task<string> ReadTextAsync(
        string? text, string? file, bool fromStdin, string what, CancellationToken cancellationToken)
    {
        string value;
        if (text is not null)
        {
            value = text;
        }
        else if (file is not null)
        {
            if (!File.Exists(file))
            {
                throw new FileNotFoundException($"The {what} file does not exist: {file}", file);
            }

            value = await File.ReadAllTextAsync(file, cancellationToken);
        }
        else if (fromStdin)
        {
            value = await input.ReadToEndAsync(cancellationToken);
        }
        else
        {
            throw new ArgumentException($"No {what} was provided.");
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException($"The {what} is empty.");
        }

        return value;
    }

    private void Write<T>(OwlCommand command, T payload, string summary)
    {
        output.WriteLine(command.Json
            ? JsonSerializer.Serialize(payload, JsonOptions)
            : summary);
    }
}
