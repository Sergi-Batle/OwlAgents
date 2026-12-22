using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Lookup;

namespace OwlAgents.Core.Services.Claude;

// El contrato vive en IAgentProvider; esta interfaz solo da un tipo con nombre para el DI y los tests.
public interface IClaudeAgentSessionManager : IAgentProvider
{
}

// Integracion directa con Claude Code CLI headless (transport oficial del Agent SDK para hosts que no
// son TS/Python): un proceso `claude -p --input-format stream-json --output-format stream-json` por
// sesion activa. El session_id del evento init se persiste en el campo AgentSession.ExternalSessionId
// y permite resucitar la sesion con `--resume` tras idle-kill o reinicio de la API. La persistencia y
// los contratos AgentSession siguen siendo la frontera de compatibilidad (como Codex).
public sealed class ClaudeAgentSessionManager : IClaudeAgentSessionManager, IAgentNativeSessionBrowser, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly BaseTypes.Options.AgentRuntimeOptions _options;
    private readonly ILogger<ClaudeAgentSessionManager> _logger;
    private readonly IAgentQuestionCoordinator? _questions;
    private readonly ConcurrentDictionary<string, ClaudeSession> _sessions = new(StringComparer.Ordinal);
    private string? _resolvedExe;
    private volatile bool _disposing;

    public ClaudeAgentSessionManager(IServiceScopeFactory scopes,
        IOptions<BaseTypes.Options.AgentRuntimeOptions> options,
        ILogger<ClaudeAgentSessionManager> logger,
        IAgentQuestionCoordinator? questions = null)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
        _questions = questions;
    }

    public string Key => "claude";

    // "claude-code" se acepta como alias legacy de configuraciones y clientes antiguos.
    public IReadOnlyList<string> Aliases { get; } = ["claude-code"];

    public AgentProviderCapabilities Capabilities { get; } = new()
    {
        SupportsResume = true,              // --resume <session_id>
        SupportsSteering = true,            // mensajes user por stdin durante el turno
        SupportsFileChanges = true,
        SupportsUsageReporting = true,      // el evento result trae usage (aun no se persiste)
        SupportsImages = true,
        SupportsFollowUp = true,
        SupportsManualCompaction = true,
        SupportsSessionListing = true,
        SupportsReconcile = true,
        SupportsIdleSweep = true,
        ThinkingLevels = ["low", "medium", "high", "xhigh", "max", "ultra", "ultracode"],
        ThinkingNote = "claude --effort low|medium|high|xhigh|max; ultra/ultracode degradan a max."
    };

    public static bool IsClaudeProvider(string? provider)
        => provider?.Trim().ToLowerInvariant() is "claude" or "claude-code";

    // Valores validos de `claude --effort` (CLI 2.1.201): low/medium/high/xhigh/max. 'ultracode' era un
    // alias historico => max. Desconocido => null (se omite el flag y decide la CLI).
    public static string? MapEffort(string? thinking) => thinking?.Trim().ToLowerInvariant() switch
    {
        "low" or "medium" or "high" or "xhigh" or "max" => thinking.Trim().ToLowerInvariant(),
        "ultracode" or "ultra" => "max",
        _ => null
    };

    // Las sesiones Owl no presentan approvals de Bash/Edit/Write: siguen en bypassPermissions.
    // --permission-prompt-tool stdio no esta en --help, pero es el flag medido que mete
    // AskUserQuestion y ExitPlanMode en el inventario headless. Sin el, el CLI responde
    // "No such tool available: AskUserQuestion" aunque el modo sea bypassPermissions.
    // El flag convive con ese modo: Bash/Edit/Write no piden can_use_tool; AskUserQuestion si.
    public static IReadOnlyList<string> BuildArguments(string? model, string? effort, string? resumeSessionId)
    {
        var args = new List<string>
        {
            "-p",
            "--input-format", "stream-json",
            "--output-format", "stream-json",
            "--verbose",
            "--include-partial-messages",
            "--permission-mode", "bypassPermissions",
            "--permission-prompt-tool", "stdio"
        };
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model.Trim()]);
        if (!string.IsNullOrWhiteSpace(effort)) args.AddRange(["--effort", effort.Trim()]);
        if (!string.IsNullOrWhiteSpace(resumeSessionId)) args.AddRange(["--resume", resumeSessionId.Trim()]);
        return args;
    }

    public static string BuildUserMessageJson(string text)
        => BuildUserMessageJson([], text);

    public static string BuildUserMessageJson(IReadOnlyList<AgentInputItemData>? input, string? fallbackText = null)
        => JsonSerializer.Serialize(new
        {
            type = "user",
            message = new { role = "user", content = AgentRichInput.Claude(input, fallbackText) }
        });

    public static string BuildInterruptJson(string requestId)
        => JsonSerializer.Serialize(new
        {
            type = "control_request",
            request_id = requestId,
            request = new { subtype = "interrupt" }
        });

    // Discrimina los eventos stream-json que importan; linea no-JSON o tipo desconocido => null.
    public static ClaudeEvent? ParseEventLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var type = ReadString(root, "type");
            switch (type)
            {
                case "system" when string.Equals(ReadString(root, "subtype"), "init", StringComparison.Ordinal):
                    return new ClaudeEvent(ClaudeEventKind.Init, SessionId: ReadString(root, "session_id"));
                case "system" when string.Equals(ReadString(root, "subtype"), "compact_boundary", StringComparison.Ordinal):
                    return new ClaudeEvent(ClaudeEventKind.ContextCleared, MessageId: ReadString(root, "uuid"));
                case "assistant" when root.TryGetProperty("message", out var message):
                    return new ClaudeEvent(ClaudeEventKind.Assistant,
                        MessageId: ReadString(message, "id"),
                        Texts: ExtractAssistantTexts(message), Tools: ExtractFileTools(message),
                        GenericTools: ExtractGenericTools(message), Context: ParseAssistantContext(root, message));
                case "user" when root.TryGetProperty("message", out var resultMessage):
                    return new ClaudeEvent(ClaudeEventKind.ToolResult, Results: ExtractToolResults(resultMessage));
                case "result":
                    var isError = root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True;
                    return new ClaudeEvent(ClaudeEventKind.Result, IsError: isError,
                        Reason: isError ? ReadString(root, "result") ?? ReadString(root, "subtype") : null,
                        MessageId: ReadString(root, "uuid"), Usage: ParseUsage(root));
                case "stream_event":
                    return ParseStreamEvent(root);
                default:
                    return null;
            }
        }
        catch (JsonException) { return null; }
    }

    // stream_event envuelve un evento Anthropic en `event` (message_start, content_block_*, message_stop...).
    public static ClaudeEvent? ParseStreamEvent(JsonElement root)
    {
        if (!root.TryGetProperty("event", out var nested) || nested.ValueKind != JsonValueKind.Object)
            return new ClaudeEvent(ClaudeEventKind.Delta);

        var eventType = ReadString(nested, "type");
        var index = nested.TryGetProperty("index", out var idx) && idx.ValueKind == JsonValueKind.Number &&
                    idx.TryGetInt32(out var i) ? i : (int?)null;

        switch (eventType)
        {
            case "message_start":
            {
                string? msgId = null;
                if (nested.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object)
                    msgId = ReadString(msg, "id");
                return new ClaudeEvent(ClaudeEventKind.Delta, MessageId: msgId, DeltaType: "message_start");
            }
            case "content_block_start":
            {
                string? blockType = null, toolId = null, toolName = null;
                if (nested.TryGetProperty("content_block", out var block) && block.ValueKind == JsonValueKind.Object)
                {
                    blockType = ReadString(block, "type");
                    toolId = ReadString(block, "id");
                    toolName = ReadString(block, "name");
                }
                return new ClaudeEvent(ClaudeEventKind.Delta, DeltaType: "content_block_start",
                    BlockIndex: index, BlockType: blockType, ToolId: toolId, ToolName: toolName);
            }
            case "content_block_delta":
            {
                string? deltaType = null, text = null, partialJson = null;
                if (nested.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                {
                    deltaType = ReadString(delta, "type");
                    text = ReadString(delta, "text") ?? ReadString(delta, "thinking");
                    partialJson = ReadString(delta, "partial_json");
                }
                return new ClaudeEvent(ClaudeEventKind.Delta, DeltaType: deltaType ?? "content_block_delta",
                    BlockIndex: index, Text: text, PartialJson: partialJson);
            }
            case "content_block_stop":
                return new ClaudeEvent(ClaudeEventKind.Delta, DeltaType: "content_block_stop", BlockIndex: index);
            case "message_stop":
                return new ClaudeEvent(ClaudeEventKind.Delta, DeltaType: "message_stop");
            default:
                return new ClaudeEvent(ClaudeEventKind.Delta, DeltaType: eventType);
        }
    }

    // Bloques de texto del mensaje assistant; thinking/tool_use no se persisten como chat.
    public static IReadOnlyList<string> ExtractAssistantTexts(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return [];
        return content.EnumerateArray()
            .Where(block => string.Equals(ReadString(block, "type"), "text", StringComparison.Ordinal))
            .Select(block => ReadString(block, "text") ?? "")
            .ToList();
    }

    private static IReadOnlyList<ClaudeFileTool> ExtractFileTools(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return [];
        return content.EnumerateArray().Where(block => ReadString(block, "type") == "tool_use")
            .Select(block => new ClaudeFileTool(ReadString(block, "id"), ReadString(block, "name"),
                block.TryGetProperty("input", out var input)
                    ? ReadString(input, "file_path") ?? ReadString(input, "notebook_path") ?? ReadString(input, "path")
                    : null))
            .Where(tool => tool.Name is "Edit" or "Write" or "NotebookEdit" && !string.IsNullOrWhiteSpace(tool.Path)).ToList();
    }

    // Todas las tool_use genericas (no solo Edit/Write) para filas de chat.
    private static IReadOnlyList<ClaudeGenericTool> ExtractGenericTools(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return [];
        return content.EnumerateArray().Where(block => ReadString(block, "type") == "tool_use")
            .Select(block =>
            {
                JsonElement? input = block.TryGetProperty("input", out var inp) ? inp : null;
                return new ClaudeGenericTool(
                    ReadString(block, "id"),
                    ReadString(block, "name"),
                    input is { } i ? PrettyToolInput(i) : null,
                    input is { } j
                        ? ReadString(j, "file_path") ?? ReadString(j, "notebook_path") ?? ReadString(j, "path")
                            ?? ReadString(j, "command") ?? ShortArg(j)
                        : null);
            })
            .Where(tool => !string.IsNullOrWhiteSpace(tool.Name))
            .ToList();
    }

    private static IReadOnlyList<ClaudeToolResult> ExtractToolResults(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return [];
        return content.EnumerateArray().Where(block => ReadString(block, "type") == "tool_result")
            .Select(block =>
            {
                var isError = block.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                string? contentText = null;
                if (block.TryGetProperty("content", out var c))
                    contentText = c.ValueKind == JsonValueKind.String ? c.GetString()
                        : c.ValueKind == JsonValueKind.Array
                            ? string.Join("\n", c.EnumerateArray()
                                .Select(part => ReadString(part, "text"))
                                .Where(t => !string.IsNullOrWhiteSpace(t)))
                            : c.GetRawText();
                return new ClaudeToolResult(ReadString(block, "tool_use_id"), !isError, TruncateDetail(contentText));
            }).ToList();
    }

    private static string? PrettyToolInput(JsonElement input)
    {
        try
        {
            return JsonSerializer.Serialize(input, new JsonSerializerOptions { WriteIndented = true });
        }
        catch { return input.GetRawText(); }
    }

    private static string? ShortArg(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        foreach (var prop in input.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { Length: > 0 } s)
                return s.Length <= 80 ? s : s[..80] + "…";
        }
        return null;
    }

    private static string? TruncateDetail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Length <= 4000 ? value : value[..4000] + "\n… (truncado)";
    }

    private static bool IsFileEditTool(string? name)
        => name is "Edit" or "Write" or "NotebookEdit";

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => Task.FromResult(ResolveExe() is not null);

    public Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit,
        CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
        return Task.FromResult(NativeSessionFiles.ListJsonl(Key, root, limit));
    }

    // `--resume` del siguiente send carga la sesión; no hace falta proceso hasta entonces.
    public Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(
        string externalSessionId, CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude", "projects");
        return Task.FromResult(NativeSessionFiles.ReadTranscript(root, externalSessionId));
    }

    public async Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
    {
        var cwd = ResolveWorkingDirectory(command.Worktree, command.Repo);
        var session = new ClaudeSession(command.InternalSessionId) { Cwd = cwd };
        session.Output = CreateOutputWriter(session);
        if (!_sessions.TryAdd(command.InternalSessionId, session))
            throw new InvalidOperationException($"Sesion claude ya activa: {command.InternalSessionId}.");

        await session.Gate.WaitAsync(ct);
        try
        {
            SpawnLocked(session, cwd,
                BuildArguments(command.Model, MapEffort(command.Thinking), null),
                command.CorrelationId);
            await WriteUserMessageLockedAsync(session, command.Input, command.Prompt, ct);
        }
        catch
        {
            _sessions.TryRemove(command.InternalSessionId, out _);
            session.KillProcess();
            throw;
        }
        finally { session.Gate.Release(); }
    }

    public async Task SendMessageAsync(SendMessageCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        var session = _sessions.GetOrAdd(command.InternalSessionId, id =>
        {
            var s = new ClaudeSession(id);
            s.Output = CreateOutputWriter(s);
            return s;
        });
        session.Output ??= CreateOutputWriter(session);
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.PendingCompaction is not null)
                throw new InvalidOperationException("Claude esta compactando el contexto.");
            if (!session.IsProcessAlive())
            {
                // Idle-kill o API reiniciada: respawn con --resume sobre el session_id persistido.
                if (string.IsNullOrWhiteSpace(sessionData.ExternalSessionId))
                    throw new InvalidOperationException("La sesion no tiene session_id de claude asociado todavia.");
                session.ClaudeSessionId = sessionData.ExternalSessionId;
                var cwd = ResolveWorkingDirectory(sessionData.Worktree, sessionData.Repo);
                session.Cwd = cwd;
                var model = await ResolveModelAsync(sessionData.LlmTypeID, ct);
                SpawnLocked(session, cwd,
                    BuildArguments(model, MapEffort(sessionData.Thinking), sessionData.ExternalSessionId), null);
            }
            await WriteUserMessageLockedAsync(session, command.Input, command.Message, ct);
        }
        finally { session.Gate.Release(); }
        await PublishStatusAsync(session, "Running", null, ct);
    }

    public async Task CompactSessionAsync(CompactSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(command.InternalSessionId, out var session) || !session.IsProcessAlive())
            throw new InvalidOperationException("Claude debe estar cargado para compactar.");
        try
        {
            await session.Gate.WaitAsync(ct);
            try
            {
                if (session.TurnActive) throw new InvalidOperationException("Claude tiene un turno activo.");
                if (session.PendingCompaction is not null)
                    throw new InvalidOperationException("Ya hay una compactacion de Claude en curso.");
                session.PendingCompaction = command;
                await session.WriteLineAsync(BuildUserMessageJson("/compact"), ct);
                session.BeginTurn();
            }
            finally { session.Gate.Release(); }
        }
        catch (Exception ex)
        {
            session.PendingCompaction = null;
            await PublishCompactionAsync(command, "failed", Truncate(ex.Message), CancellationToken.None);
            throw;
        }
    }

    public async Task StopSessionAsync(StopSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(command.InternalSessionId, out var session) && session.IsProcessAlive())
        {
            session.PendingStop = true;
            if (session.TurnActive)
            {
                // Interrupt cooperativo; si la CLI no lo soporta o no responde, kill a los 5s. La
                // sesion sigue siendo resumible por --resume (historial persistido por la CLI).
                try
                {
                    await session.Gate.WaitAsync(ct);
                    try { await session.WriteLineAsync(BuildInterruptJson(Guid.NewGuid().ToString("N")), ct); }
                    finally { session.Gate.Release(); }
                    await Task.WhenAny(session.TurnDone.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Interrupt claude fallo sesion={Session}; se mata el proceso.",
                        command.InternalSessionId);
                }
            }
        }
        RemoveAndKill(command.InternalSessionId);
        // Se libera el proceso; el siguiente mensaje lo reabre con --resume.
        await PublishStatusForIdAsync(command.InternalSessionId, sessionData.ExternalSessionId,
            "Stopped", "detenida por usuario", ct);
    }

    public IReadOnlyList<ReconcileSessionItem> SnapshotActiveSessions()
        => _sessions.Values.Where(s => s.IsProcessAlive()).Select(s => new ReconcileSessionItem
        {
            InternalSessionId = s.InternalSessionId,
            ExternalSessionId = s.ClaudeSessionId ?? "",
            Status = s.TurnActive ? "running" : "idle"
        }).ToList();

    // Mata procesos sin turno activo que superan el idle; NO toca la DB: la sesion queda
    // Idle y siguiente send respawnea con --resume.
    public Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - idleAfter;
        foreach (var session in _sessions.Values)
            if (!session.TurnActive && session.LastActivityUtc < cutoff)
            {
                _logger.LogInformation("Sesion claude {Session} idle desde {Since:o}; proceso liberado.",
                    session.InternalSessionId, session.LastActivityUtc);
                RemoveAndKill(session.InternalSessionId);
            }
        return Task.CompletedTask;
    }

    // ============================ proceso / read loop ============================

    private void SpawnLocked(ClaudeSession session, string cwd, IReadOnlyList<string> args, string? correlationId)
    {
        var exe = ResolveExe()
            ?? throw new FileNotFoundException("claude no esta disponible en PATH ni en Agents:ClaudeExePath.");
        var process = Process.Start(AgentCliLauncher.CreatePsi(exe, args, cwd))
            ?? throw new InvalidOperationException("No se pudo iniciar claude.");
        session.Attach(process);
        session.ReaderTask = ReadLoopAsync(session, process, correlationId);
        session.StderrTask = ReadStderrAsync(session, process);
        _logger.LogInformation("claude iniciado pid={Pid} sesion={Session} resume={Resume}.",
            process.Id, session.InternalSessionId, args.Contains("--resume"));
    }

    private async Task WriteUserMessageLockedAsync(ClaudeSession session, IReadOnlyList<AgentInputItemData>? input,
        string? fallbackText, CancellationToken ct)
    {
        await session.WriteLineAsync(BuildUserMessageJson(input, fallbackText), ct);
        session.BeginTurn();
    }

    private async Task ReadLoopAsync(ClaudeSession session, Process process, string? correlationId)
    {
        try
        {
            while (!_disposing && await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var control = ClaudeControlProtocol.Parse(line);
                if (control is not null)
                {
                    if (ClaudeControlProtocol.IsAskUserQuestion(control))
                        DispatchAskUserQuestion(session, control);
                    // ExitPlanMode tambien llega por este canal. Se permite al momento para no
                    // dejar el turno colgado: no es AskUserQuestion ni un permiso de Bash/Edit/Write.
                    else if (ClaudeControlProtocol.IsPermissionRequest(control))
                        _ = Task.Run(() => WriteControlAsync(session, ClaudeControlProtocol.BuildAllowOriginal(control)));
                    continue;
                }
                try { await HandleEventAsync(session, correlationId, ParseEventLine(line)); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fallo procesando evento claude sesion={Session}.",
                        session.InternalSessionId);
                }
            }
        }
        catch (Exception ex) when (!_disposing)
        {
            _logger.LogWarning(ex, "Lectura stdout claude interrumpida sesion={Session}.", session.InternalSessionId);
        }

        _questions?.AbandonSession(session.InternalSessionId, "claude cli exited");

        // EOF: si murio a mitad de turno (y no lo matamos nosotros) la sesion queda Failed; el
        // historial sigue resumible via --resume gracias a ExternalSessionId en DB.
        var abnormal = session.TurnActive && !session.PendingStop && !_disposing;
        var pendingCompaction = session.TakePendingCompaction();
        session.EndTurn();
        _sessions.TryRemove(new KeyValuePair<string, ClaudeSession>(session.InternalSessionId, session));
        if (pendingCompaction is not null)
            await PublishCompactionAsync(pendingCompaction, "failed", "claude cli exited",
                CancellationToken.None);
        if (abnormal)
            await PublishStatusAsync(session, "Failed", "claude cli exited", CancellationToken.None);
    }

    private async Task HandleEventAsync(ClaudeSession session, string? correlationId, ClaudeEvent? evt)
    {
        if (evt?.Kind == ClaudeEventKind.Assistant && evt.Context is { } context)
            session.LatestContext = context;
        switch (evt?.Kind)
        {
            case ClaudeEventKind.ContextCleared:
                session.LatestContext = null;
                await WithBusinessAsync((business, ct) => business.PublishSessionUsageAsync(new SessionUsageChangedEvent
                {
                    InternalSessionId = session.InternalSessionId, CounterKind = "context", Kind = "context",
                    Source = "claude.compact_boundary", EventId = evt.MessageId,
                    ContextKind = "last-model-response-input", ObservedAt = DateTime.UtcNow, Ts = DateTime.UtcNow
                }, ct), CancellationToken.None);
                break;
            case ClaudeEventKind.Init when !string.IsNullOrWhiteSpace(evt.SessionId):
                var firstInit = session.ClaudeSessionId is null;
                session.ClaudeSessionId = evt.SessionId;
                // El writer ya existe (puede tener deltas dentro): solo se le pasa el id externo.
                if (session.Output is null) session.Output = CreateOutputWriter(session);
                else session.Output.SetExternalSessionId(evt.SessionId);
                if (firstInit)
                    await WithBusinessAsync((business, ct) => business.OnSessionStartedAsync(new SessionStartedEvent
                    {
                        CorrelationId = correlationId,
                        InternalSessionId = session.InternalSessionId,
                        ExternalSessionId = evt.SessionId!,
                        Provider = "claude",
                        StartedAt = DateTime.UtcNow
                    }, ct), CancellationToken.None);
                await PublishStatusAsync(session, "Running", null, CancellationToken.None);
                break;

            case ClaudeEventKind.Delta:
                await HandleDeltaAsync(session, evt);
                break;

            case ClaudeEventKind.Assistant when evt.Texts is { Count: > 0 }:
                var messageId = evt.MessageId ?? Guid.NewGuid().ToString("N");
                for (var i = 0; i < evt.Texts.Count; i++)
                {
                    var text = evt.Texts[i];
                    if (string.IsNullOrWhiteSpace(text) || !session.PublishedBlocks.Add($"{messageId}:{i}"))
                        continue;
                    // Sin partials previos: sella el bloque completo (misma forma que hoy).
                    var blockId = $"{messageId}:{i}";
                    if (session.Output is not null)
                        await session.Output.Seal(blockId, "agent", canonico: text);
                    else
                        await PublishOutputAsync(session, $"claude:{session.ClaudeSessionId}:{messageId}:{i}", text);
                }
                if (evt.Tools is { Count: > 0 })
                    await RememberFileToolsAsync(session, evt.Tools);
                await PublishGenericToolsFromAssistantAsync(session, evt);
                break;

            case ClaudeEventKind.Assistant when evt.Tools is { Count: > 0 }:
                await RememberFileToolsAsync(session, evt.Tools);
                await PublishGenericToolsFromAssistantAsync(session, evt);
                break;

            case ClaudeEventKind.ToolResult when evt.Results is { Count: > 0 }:
                foreach (var result in evt.Results)
                {
                    // Fila tool final con el mismo MessageId (tool_use_id) que abrio el stream: el
                    // estado va al final del Detail, que es como el desktop pinta el verbo en rojo.
                    if (!string.IsNullOrWhiteSpace(result.ToolUseId) &&
                        session.OpenTools.TryGetValue(result.ToolUseId!, out var openTool) &&
                        !IsFileEditTool(openTool.Name) &&
                        session.Output is not null)
                    {
                        await session.Output.PublishTool(result.ToolUseId!, openTool.Stream,
                            openTool.Title ?? openTool.Name,
                            AgentToolRows.WithStatus(result.Detail, result.Succeeded), phase: "final");
                        session.OpenTools.Remove(result.ToolUseId!);
                    }

                    if (string.IsNullOrWhiteSpace(result.ToolUseId) || !session.TryTakeTool(result.ToolUseId, out var tool) || !result.Succeeded) continue;
                    // Acotada y fuera del bucle que lee stdout de claude (ver FileSnapshotReader).
                    var snapshot = await FileSnapshotReader.ReadAsync(session.Cwd, tool.Path);
                    if (!snapshot.IsAvailable) continue;
                    var after = snapshot.Text;
                    if (tool.Before == after) continue;
                    var kind = tool.Before is null ? "add" : after is null ? "delete" : "update";
                    await WithBusinessAsync((business, ct) => business.PublishSessionFileChangesAsync(session.InternalSessionId,
                        $"claude:{session.ClaudeSessionId}:{result.ToolUseId}",
                        [new SessionFileChangePayload { Path = tool.Path, Kind = kind,
                            Diff = SessionFileChangeNormalizer.CreateUnifiedDiff(tool.Path, tool.Before, after, kind) }], session.Cwd, ct), CancellationToken.None);
                }
                break;

            case ClaudeEventKind.Result:
                session.EndTurn();
                if (evt.Usage is not null)
                    await PublishUsageAsync(session, evt.Usage, evt.MessageId, CancellationToken.None);
                var compaction = session.TakePendingCompaction();
                if (compaction is not null)
                    await PublishCompactionAsync(compaction, evt.IsError ? "failed" : "completed",
                        evt.IsError ? Truncate(evt.Reason ?? "error") : null, CancellationToken.None);
                if (session.PendingStop) break; // StopSessionAsync publica Stopped y mata el proceso.
                if (evt.IsError)
                    await PublishStatusAsync(session, "Failed", Truncate(evt.Reason ?? "error"), CancellationToken.None);
                else
                    await PublishStatusAsync(session, "Idle", null, CancellationToken.None);
                break;
        }
    }

    private async Task HandleDeltaAsync(ClaudeSession session, ClaudeEvent evt)
    {
        switch (evt.DeltaType)
        {
            case "message_start" when !string.IsNullOrWhiteSpace(evt.MessageId):
                session.CurrentMessageId = evt.MessageId;
                break;

            case "content_block_start":
            {
                var msgId = session.CurrentMessageId ?? "msg";
                var index = evt.BlockIndex ?? 0;
                var blockKey = $"{msgId}:{index}";
                session.BlockTypes[index] = evt.BlockType ?? "text";
                if (string.Equals(evt.BlockType, "tool_use", StringComparison.Ordinal) &&
                    !IsFileEditTool(evt.ToolName))
                {
                    // La fila se identifica SIEMPRE por tool_use_id: el tool_result que la cierra solo
                    // trae ese id. Con blockKey saldrian dos filas (una abierta y otra cerrada).
                    var name = evt.ToolName ?? "tool";
                    var open = new ClaudeOpenTool(evt.ToolId ?? blockKey, name,
                        AgentToolRows.StreamFor(name), new StringBuilder()) { Title = name };
                    session.OpenTools[blockKey] = open;
                    if (!string.IsNullOrWhiteSpace(evt.ToolId))
                        session.OpenTools[evt.ToolId!] = open;
                    if (session.Output is not null)
                        await session.Output.PublishTool(open.RowId, open.Stream, name, null, phase: "part");
                }
                break;
            }

            case "text_delta" when !string.IsNullOrEmpty(evt.Text):
            {
                var msgId = session.CurrentMessageId ?? "msg";
                var index = evt.BlockIndex ?? 0;
                var blockKey = $"{msgId}:{index}";
                session.Output?.AppendDelta(blockKey, "agent", evt.Text!);
                break;
            }

            case "thinking_delta" when !string.IsNullOrEmpty(evt.Text):
            {
                var msgId = session.CurrentMessageId ?? "msg";
                var index = evt.BlockIndex ?? 0;
                var blockKey = $"{msgId}:{index}";
                session.Output?.AppendDelta(blockKey, "reasoning", evt.Text!);
                break;
            }

            case "input_json_delta" when !string.IsNullOrEmpty(evt.PartialJson):
            {
                var msgId = session.CurrentMessageId ?? "msg";
                var index = evt.BlockIndex ?? 0;
                var blockKey = $"{msgId}:{index}";
                if (session.OpenTools.TryGetValue(blockKey, out var open))
                    open.InputJson.Append(evt.PartialJson);
                break;
            }

            case "content_block_stop":
            {
                var msgId = session.CurrentMessageId ?? "msg";
                var index = evt.BlockIndex ?? 0;
                var blockKey = $"{msgId}:{index}";
                var blockType = session.BlockTypes.GetValueOrDefault(index);
                if (string.Equals(blockType, "tool_use", StringComparison.Ordinal) &&
                    session.OpenTools.TryGetValue(blockKey, out var openTool) &&
                    !IsFileEditTool(openTool.Name) &&
                    session.Output is not null)
                {
                    var input = openTool.InputJson.ToString();
                    string? pretty = null;
                    string? shortArg = null;
                    if (!string.IsNullOrWhiteSpace(input))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(input);
                            pretty = PrettyToolInput(doc.RootElement);
                            shortArg = ShortArg(doc.RootElement);
                        }
                        catch { pretty = input; shortArg = input.Length <= 80 ? input : input[..80] + "…"; }
                    }
                    openTool.Title = ComposeToolTitle(openTool.Name, openTool.Stream, shortArg);
                    await session.Output.PublishTool(openTool.RowId, openTool.Stream, openTool.Title,
                        pretty, phase: "part");
                }
                else if (blockType is "text" or "thinking" && session.Output is not null)
                {
                    var stream = blockType == "thinking" ? "reasoning" : "agent";
                    await session.Output.Seal(blockKey, stream, canonico: null);
                }
                break;
            }

            case "message_stop":
                // Sella bloques abiertos residuales.
                if (session.Output is not null)
                    await session.Output.FlushAsync();
                session.CurrentMessageId = null;
                break;
        }
    }

    private async Task PublishGenericToolsFromAssistantAsync(ClaudeSession session, ClaudeEvent evt)
    {
        // Cuando no hay stream parcial, el mensaje assistant monolitico trae tool_use completos.
        // Edit/Write/NotebookEdit no publican filas tool (ya van a files).
        if (session.Output is null || evt.GenericTools is not { Count: > 0 }) return;
        foreach (var tool in evt.GenericTools)
        {
            if (IsFileEditTool(tool.Name) || string.IsNullOrWhiteSpace(tool.Id)) continue;
            if (!session.PublishedBlocks.Add($"tool:{tool.Id}")) continue;
            var name = tool.Name ?? "tool";
            var stream = AgentToolRows.StreamFor(name);
            var title = ComposeToolTitle(name, stream, tool.ShortArg);
            // Puede existir ya por el camino de partials: el MessageId es el mismo (tool_use_id),
            // asi que la fila se actualiza en sitio en vez de duplicarse.
            if (!session.OpenTools.TryGetValue(tool.Id!, out var open))
            {
                open = new ClaudeOpenTool(tool.Id!, name, stream, new StringBuilder(tool.InputJson ?? ""));
                session.OpenTools[tool.Id!] = open;
            }
            open.Title = title;
            await session.Output.PublishTool(tool.Id!, open.Stream, title, tool.InputJson, phase: "part");
        }
    }

    // Los comandos se muestran tal cual ("Ejecutado git status"); el resto lleva "Nombre · argumento".
    private static string ComposeToolTitle(string name, string stream, string? shortArg)
    {
        if (string.IsNullOrWhiteSpace(shortArg)) return name;
        return stream == AgentToolRows.Command
            ? AgentToolRows.SingleLine(shortArg)
            : $"{name} · {AgentToolRows.SingleLine(shortArg, 120)}";
    }

    private SessionOutputWriter CreateOutputWriter(ClaudeSession session)
        => new(session.InternalSessionId, session.ClaudeSessionId, "claude",
            (evt, token) => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(evt, ct), token),
            _logger);

    private async Task ReadStderrAsync(ClaudeSession session, Process process)
    {
        try
        {
            while (!_disposing && await process.StandardError.ReadLineAsync() is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                    _logger.LogDebug("claude[{Session}]: {Line}", session.InternalSessionId, line);
        }
        catch { /* proceso muerto */ }
    }

    // ============================ helpers ============================

    private void RemoveAndKill(string internalSessionId)
    {
        _questions?.AbandonSession(internalSessionId, "claude process stopped");
        if (_sessions.TryRemove(internalSessionId, out var session)) session.KillProcess();
    }

    private void DispatchAskUserQuestion(ClaudeSession session, ClaudeControlRequest request) =>
        _ = Task.Run(() => HandleAskUserQuestionAsync(session, request));

    private async Task HandleAskUserQuestionAsync(ClaudeSession session, ClaudeControlRequest request)
    {
        string? questionId = null;
        try
        {
            if (_questions is null)
            {
                _logger.LogError("Claude pidio AskUserQuestion sin coordinador; se omite {Id}.", request.RequestId);
                await WriteControlAsync(session, ClaudeControlProtocol.BuildDeny(request.RequestId,
                    "Interactive questions are not available"));
                return;
            }
            var lease = _questions.Register(ClaudeControlProtocol.ToRegistration(session.InternalSessionId, request));
            if (!lease.Created) return;
            questionId = lease.Question.QuestionRequestId;
            var delivery = await lease.Delivery.ConfigureAwait(false);
            if (delivery.Kind == AgentQuestionDeliveryKind.Lost) return;
            await WriteControlAsync(session, ClaudeControlProtocol.BuildAskResponse(request, delivery));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fallo respondiendo AskUserQuestion sesion={Session} id={Id}.",
                session.InternalSessionId, request.RequestId);
            if (questionId is not null) _questions?.NoteDeliveryFailed(questionId, ex.Message);
        }
    }

    private async Task WriteControlAsync(ClaudeSession session, string json)
    {
        if (!session.IsProcessAlive()) throw new IOException("claude stdin cerrado");
        await session.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (!session.IsProcessAlive()) throw new IOException("claude stdin cerrado");
            await session.WriteLineAsync(json, CancellationToken.None);
        }
        finally { session.Gate.Release(); }
    }

    private async Task<string?> ResolveModelAsync(int? llmTypeId, CancellationToken ct)
    {
        if (llmTypeId is null) return null;
        using var scope = _scopes.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<IAgentDbConnectionFactory>();
        var lookups = scope.ServiceProvider.GetRequiredService<LookupDatabase>();
        await using var conn = await factory.OpenAsync(ct);
        var llm = await lookups.GetLlmTypeByIdAsync(conn, llmTypeId.Value, ct);
        return string.IsNullOrWhiteSpace(llm?.ModelId) ? null : llm!.ModelId;
    }

    private string? ResolveExe()
        => _resolvedExe ??= AgentCliLauncher.ResolveExe(_options.ClaudeExePath,
            OperatingSystem.IsWindows() ? ["claude.exe", "claude.cmd"] : ["claude"],
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".local", "bin", "claude.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "npm", "claude.cmd")
            ]);

    private static string ResolveWorkingDirectory(string? worktree, string repo)
    {
        var cwd = Path.GetFullPath(!string.IsNullOrWhiteSpace(worktree) ? worktree! : repo);
        if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"No existe cwd claude: {cwd}");
        return cwd;
    }

    private Task PublishOutputAsync(ClaudeSession session, string sourceEventId, string text)
        => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = session.InternalSessionId,
            ExternalSessionId = session.ClaudeSessionId,
            Seq = 0,
            SourceEventId = sourceEventId,
            Stream = "agent",
            Chunk = text.TrimEnd(),
            Ts = DateTime.UtcNow
        }, ct), CancellationToken.None);

    private Task PublishStatusAsync(ClaudeSession session, string status, string? reason, CancellationToken ct)
        => PublishStatusForIdAsync(session.InternalSessionId, session.ClaudeSessionId, status, reason, ct);

    private Task PublishStatusForIdAsync(string internalSessionId, string? agentId, string status,
        string? reason, CancellationToken ct)
        => WithBusinessAsync((business, token) => business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = internalSessionId,
            ExternalSessionId = agentId,
            Status = status,
            Reason = reason,
            Ts = DateTime.UtcNow
        }, token), ct);

    private Task PublishCompactionAsync(CompactSessionCommand command, string status, string? reason,
        CancellationToken ct)
        => WithBusinessAsync((business, token) => business.PublishSessionCompactionAsync(new SessionCompactionEvent
        {
            InternalSessionId = command.InternalSessionId, OperationId = command.OperationId,
            Status = status, Reason = reason, Ts = DateTime.UtcNow
        }, token), ct);

    private Task PublishUsageAsync(ClaudeSession session, ClaudeUsage usage, string? eventId, CancellationToken ct)
        => WithBusinessAsync((business, token) => business.PublishSessionUsageAsync(CreateUsageEvent(
            session.InternalSessionId, eventId ?? session.UsageTurnId, usage, session.LatestContext), token), ct);

    internal static SessionUsageChangedEvent CreateUsageEvent(string sessionId, string eventId,
        ClaudeUsage usage, ClaudeContextSnapshot? context)
    {
        long? window = usage.ContextWindowTokens ?? context?.Window;
        if (window is null && context?.Model is { } model && usage.ModelContextWindows?.TryGetValue(model, out var reported) == true)
            window = reported;
        return new SessionUsageChangedEvent
        {
            InternalSessionId = sessionId, ProviderTurnId = eventId,
            Kind = "turn", InputTokens = usage.InputTokens, OutputTokens = usage.OutputTokens,
            CounterKind = usage.CounterKind, CostCounterKind = "snapshot", Source = "claude.result",
            EventId = eventId, ObservedAt = DateTime.UtcNow,
            CacheReadTokens = usage.CacheReadTokens, CacheWriteTokens = usage.CacheWriteTokens,
            ContextUsedTokens = usage.ContextUsedTokens ?? context?.Used, ContextWindowTokens = window,
            ContextPercent = usage.ContextPercent ?? context?.Percent, ContextKind = "last-model-response-input",
            CostUsd = usage.CostUsd, Purpose = usage.CounterKind == "snapshot" ? "provider-reported/whole-tree" : "provider-reported/main-loop",
            Ts = DateTime.UtcNow
        };
    }

    private static ClaudeContextSnapshot? ParseAssistantContext(JsonElement root, JsonElement message)
    {
        if ((root.TryGetProperty("parent_tool_use_id", out var parent) && parent.ValueKind != JsonValueKind.Null)
            || ReadString(root, "agent_id") is { Length: > 0 }) return null;
        var usage = ProviderUsageParser.Object(message, "usage");
        var input = ProviderUsageParser.Long(usage, "input_tokens");
        var read = ProviderUsageParser.Long(usage, "cache_read_input_tokens");
        var write = ProviderUsageParser.Long(usage, "cache_creation_input_tokens");
        var report = ProviderUsageParser.Object(root, "context_usage");
        return new ClaudeContextSnapshot(ReadString(message, "model"),
            ProviderUsageParser.Long(report, "total_tokens") ??
                (input.HasValue && read.HasValue && write.HasValue ? input + read + write : null),
            ProviderUsageParser.Long(report, "raw_max_tokens"), ProviderUsageParser.Percentage(report, "percentage"));
    }

    private static ClaudeUsage? ParseUsage(JsonElement root)
    {
        var usage = ProviderUsageParser.Object(root, "usage");
        var models = ProviderUsageParser.Object(root, "modelUsage");
        if (usage.ValueKind != JsonValueKind.Object && models.ValueKind != JsonValueKind.Object) return null;
        long? L(string name) => ProviderUsageParser.Long(usage, name);
        var context = ProviderUsageParser.ClaudeContext(root);
        var entries = models.ValueKind == JsonValueKind.Object ? models.EnumerateObject().ToArray() : [];
        long? Sum(string key)
        {
            var counts = entries.Select(p => ProviderUsageParser.Long(p.Value, key)).ToArray();
            return counts.Length > 0 && counts.All(n => n.HasValue) ? counts.Sum(n => n!.Value) : null;
        }
        var windows = entries.Select(p => (p.Name, Window: ProviderUsageParser.Long(p.Value, "contextWindow")))
            .Where(p => p.Window is > 0).ToDictionary(p => p.Name, p => p.Window!.Value);
        var cost = ProviderUsageParser.Number(root, "total_cost_usd");
        // A synthesized crash result can zero the restored ledger. It is not a real new total.
        var crash = ReadString(root, "subtype") == "error_during_execution" && cost == 0
            && root.TryGetProperty("stop_reason", out var stop) && stop.ValueKind == JsonValueKind.Null;
        return new ClaudeUsage(entries.Length > 0 ? (crash ? null : Sum("inputTokens")) : L("input_tokens"),
            entries.Length > 0 ? (crash ? null : Sum("outputTokens")) : L("output_tokens"),
            entries.Length > 0 ? (crash ? null : Sum("cacheReadInputTokens")) : L("cache_read_input_tokens"),
            entries.Length > 0 ? (crash ? null : Sum("cacheCreationInputTokens")) : L("cache_creation_input_tokens"),
            context.Used, context.Window, crash ? null : cost, context.Percent,
            entries.Length > 0 ? "snapshot" : "delta", windows);
    }

    private async Task WithBusinessAsync(Func<AgentSessionBusiness, CancellationToken, Task> action,
        CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AgentSessionBusiness>(), ct);
    }

    private static string Truncate(string value)
        => value.Length <= 500 ? value.Trim() : value[..500].Trim() + "...";

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        var sessions = _sessions.Values.ToList();
        _sessions.Clear();
        foreach (var session in sessions) session.KillProcess();
        var readers = sessions
            .SelectMany(s => new[] { s.ReaderTask, s.StderrTask })
            .Where(t => t is not null).Cast<Task>();
        try { await Task.WhenAll(readers); } catch { }
        foreach (var session in sessions) session.Gate.Dispose();
    }

    /// <summary>
    /// Guarda la instantanea previa de cada herramienta de fichero. Acotada y fuera del bucle de
    /// lectura: un dispositivo o una FIFO no pueden detenerlo; lo no contrastable no se recuerda.
    /// </summary>
    private static async Task RememberFileToolsAsync(ClaudeSession session, IReadOnlyList<ClaudeFileTool> tools)
    {
        var befores = await FileSnapshotReader.ReadManyAsync(session.Cwd, tools.Select(tool => tool.Path ?? "").ToList());
        for (var i = 0; i < tools.Count; i++)
            if (befores[i].IsAvailable)
                session.RememberTool(tools[i], befores[i].Text);
    }

    private sealed class ClaudeSession(string internalSessionId)
    {
        public string InternalSessionId { get; } = internalSessionId;
        public string? ClaudeSessionId { get; set; }
        public string UsageTurnId { get; private set; } = Guid.NewGuid().ToString("N");
        public ClaudeContextSnapshot? LatestContext { get; set; }
        public string? Cwd { get; set; }
        public SessionOutputWriter? Output { get; set; }
        public string? CurrentMessageId { get; set; }
        public Dictionary<int, string> BlockTypes { get; } = new();
        public Dictionary<string, ClaudeOpenTool> OpenTools { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ClaudeFileSnapshot> fileTools = new(StringComparer.Ordinal);
        public void RememberTool(ClaudeFileTool tool, string? before) { if (!string.IsNullOrWhiteSpace(tool.Id)) fileTools[tool.Id!] = new ClaudeFileSnapshot(tool.Path!, before); }
        public bool TryTakeTool(string id, out ClaudeFileSnapshot snapshot) => fileTools.Remove(id, out snapshot!);
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public HashSet<string> PublishedBlocks { get; } = new(StringComparer.Ordinal);
        public Task? ReaderTask { get; set; }
        public Task? StderrTask { get; set; }
        public volatile bool TurnActive;
        public volatile bool PendingStop;
        public CompactSessionCommand? PendingCompaction { get; set; }
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;
        public TaskCompletionSource<bool> TurnDone { get; private set; } = CreateTcs();

        private Process? _process;
        private StreamWriter? _stdin;

        public void Attach(Process process)
        {
            _process = process;
            _stdin = process.StandardInput;
            _stdin.AutoFlush = true;
            LastActivityUtc = DateTime.UtcNow;
        }

        public bool IsProcessAlive() => _process is { HasExited: false } && _stdin is not null;

        public Task WriteLineAsync(string json, CancellationToken ct)
        {
            var stdin = _stdin ?? throw new InvalidOperationException("Proceso claude no iniciado.");
            return stdin.WriteLineAsync(json.AsMemory(), ct);
        }

        public void BeginTurn()
        {
            UsageTurnId = Guid.NewGuid().ToString("N");
            LatestContext = null;
            if (TurnDone.Task.IsCompleted) TurnDone = CreateTcs();
            TurnActive = true;
            LastActivityUtc = DateTime.UtcNow;
        }

        public void EndTurn()
        {
            TurnActive = false;
            LastActivityUtc = DateTime.UtcNow;
            TurnDone.TrySetResult(true);
        }

        public CompactSessionCommand? TakePendingCompaction()
        {
            var command = PendingCompaction;
            PendingCompaction = null;
            return command;
        }

        public void KillProcess()
        {
            var process = _process;
            _process = null;
            _stdin = null;
            if (process is null) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }

        private static TaskCompletionSource<bool> CreateTcs()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public enum ClaudeEventKind { Init, Assistant, ToolResult, Result, Delta, ContextCleared }

public sealed record ClaudeEvent(ClaudeEventKind Kind, string? SessionId = null, string? MessageId = null,
    IReadOnlyList<string>? Texts = null, bool IsError = false, string? Reason = null,
    IReadOnlyList<ClaudeFileTool>? Tools = null, IReadOnlyList<ClaudeToolResult>? Results = null,
    string? DeltaType = null, int? BlockIndex = null, string? BlockType = null,
    string? ToolId = null, string? ToolName = null, string? Text = null, string? PartialJson = null,
    IReadOnlyList<ClaudeGenericTool>? GenericTools = null, ClaudeUsage? Usage = null, ClaudeContextSnapshot? Context = null);
public sealed record ClaudeUsage(long? InputTokens, long? OutputTokens, long? CacheReadTokens,
    long? CacheWriteTokens, long? ContextUsedTokens, long? ContextWindowTokens, decimal? CostUsd,
    decimal? ContextPercent = null, string CounterKind = "delta", IReadOnlyDictionary<string, long>? ModelContextWindows = null);
public sealed record ClaudeContextSnapshot(string? Model, long? Used, long? Window, decimal? Percent);
public sealed record ClaudeFileTool(string? Id, string? Name, string? Path);
public sealed record ClaudeGenericTool(string? Id, string? Name, string? InputJson, string? ShortArg);
public sealed record ClaudeToolResult(string? ToolUseId, bool Succeeded, string? Detail = null);
public sealed record ClaudeFileSnapshot(string Path, string? Before);
// RowId = tool_use_id (MessageId de la fila); Stream = command|search|tool.
public sealed record ClaudeOpenTool(string RowId, string Name, string Stream, StringBuilder InputJson)
{
    public string? Title { get; set; }
}
