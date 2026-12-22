using OwlAgents.BaseTypes.Options;
using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using OwlAgents.Database.Datas.Lookup;

namespace OwlAgents.Core.Services.Pi;

// El contrato vive en IAgentProvider; esta interfaz solo da un tipo con nombre para el DI y los tests.
public interface IPiRpcSessionManager : IAgentProvider
{
}

// Integracion directa con pi (https://pi.dev) en modo RPC: un proceso `pi --mode rpc` por sesion
// activa, JSONL por stdin/stdout. Cada sesion usa un --session-dir EXCLUSIVO
// (<PiSessionRootDir>\<InternalSessionId>) que se persiste en el campo AgentSession.ExternalSessionId;
// el resume tras idle-kill o reinicio de la API es `--continue` sobre ese dir (una unica sesion pi por
// dir => determinista). Las sesiones cargan owl-pi-runtime-guard.ts para endurecer el schema de edit
// en xAI Responses y obligar a verificar las mutaciones. Verificado con pi 0.84.4.
public sealed class PiRpcSessionManager : IPiRpcSessionManager, IAgentNativeSessionBrowser, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly BaseTypes.Options.AgentRuntimeOptions _options;
    private readonly ILogger<PiRpcSessionManager> _logger;
    private readonly IAgentQuestionCoordinator? _questions;
    private readonly ConcurrentDictionary<string, PiSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _freeformFollowUp = new(StringComparer.Ordinal);
    private string? _resolvedExe;
    private volatile bool _disposing;
    internal Func<string, string, string?, Task>? StatusPublisher { get; init; }
    internal Func<string, string, AgentTodoSnapshot, CancellationToken, Task>? TodoPublisher { get; set; }
    internal Func<SessionUsageChangedEvent, CancellationToken, Task>? UsagePublisher { get; init; }
    internal Func<PiSession, Task>? UsageRequester { get; init; }

    public PiRpcSessionManager(IServiceScopeFactory scopes,
        IOptions<BaseTypes.Options.AgentRuntimeOptions> options,
        ILogger<PiRpcSessionManager> logger,
        IAgentQuestionCoordinator? questions = null)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
        _questions = questions;
    }

    public string Key => "pi";

    /// <summary>
    /// Cuanto se espera el <c>response</c> con el que pi acusa un prompt en un proceso ya arrancado.
    /// </summary>
    private static readonly TimeSpan PromptAck = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Igual, pero cuando el proceso se acaba de respawnear con <c>--continue</c>: pi recarga la
    /// transcripcion entera del session-dir antes de aceptar comandos, y una sesion de un dia entero
    /// tarda bastante mas que un arranque limpio.
    /// </summary>
    private static readonly TimeSpan ResumePromptAck = TimeSpan.FromSeconds(180);

    public IReadOnlyList<string> Aliases { get; } = [];

    public AgentProviderCapabilities Capabilities { get; } = new()
    {
        SupportsResume = true,              // --continue sobre el mismo session-dir
        SupportsSteering = true,            // comando steer durante el turno
        SupportsFileChanges = true,
        SupportsUsageReporting = true,      // get_session_stats normalizado a snapshots incrementales
        SupportsImages = true,
        SupportsFollowUp = true,
        SupportsManualCompaction = true,
        SupportsSessionListing = true,      // ~/.pi/agent/sessions/**/*.jsonl
        SupportsReconcile = true,
        SupportsIdleSweep = true,
        ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "ultracode"],
        ThinkingNote = "pi set_thinking_level off..max; ultra/ultracode degradan a max."
    };

    public static bool IsPiProvider(string? provider)
        => string.Equals(provider?.Trim(), "pi", StringComparison.OrdinalIgnoreCase);

    // Niveles de `set_thinking_level` (pi 0.80.6): off/minimal/low/medium/high/xhigh/max.
    // ultra/ultracode son aliases historicos de thinking => max. Desconocido => null (no se manda el comando).
    public static string? MapThinkingLevel(string? thinking) => thinking?.Trim().ToLowerInvariant() switch
    {
        "off" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"
            => thinking.Trim().ToLowerInvariant(),
        "ultra" or "ultracode" => "max",
        _ => null
    };

    // Pi recibe todas sus tools; Owl no ofrece perfil restrictivo.
    public static IReadOnlyList<string> BuildArguments(string? model, string sessionDir, string? title, bool resume,
        string? runtimeGuardPath = null)
    {
        var args = new List<string> { "--mode", "rpc", "--session-dir", sessionDir };
        if (!string.IsNullOrWhiteSpace(runtimeGuardPath))
            args.AddRange(["--extension", runtimeGuardPath]);
        if (!string.IsNullOrWhiteSpace(title)) args.AddRange(["-n", title.Trim()]);
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model.Trim()]);
        if (resume) args.Add("--continue");
        return args;
    }

    public static string BuildPromptJson(string message)
        => BuildPromptJson([], message);

    public static string BuildPromptJson(IReadOnlyList<AgentInputItemData>? input, string? fallbackText = null,
        string? requestId = null, string? streamingBehavior = null)
        => JsonSerializer.Serialize(AgentRichInput.PiPrompt(input, fallbackText, "prompt", requestId, streamingBehavior));

    public static string BuildSteerJson(string message)
        => BuildSteerJson([], message);

    public static string BuildSteerJson(IReadOnlyList<AgentInputItemData>? input, string? fallbackText = null,
        string? requestId = null)
        => JsonSerializer.Serialize(AgentRichInput.PiPrompt(input, fallbackText, "steer", requestId));

    public static string BuildAbortJson() => """{"type":"abort"}""";

    public static string BuildSetThinkingLevelJson(string level)
        => JsonSerializer.Serialize(new { type = "set_thinking_level", level });

    public static string BuildSetModelJson(string model, string? requestId = null)
    {
        var normalized = (model ?? "").Trim();
        var separator = normalized.IndexOf('/');
        if (separator <= 0 || separator == normalized.Length - 1)
            throw new InvalidOperationException("El modelo de pi debe tener formato provider/modelId.");
        return JsonSerializer.Serialize(new
        {
            id = requestId,
            type = "set_model",
            provider = normalized[..separator],
            modelId = normalized[(separator + 1)..]
        });
    }

    // Id idempotente de una linea de salida. Con timestamp del mensaje (persistido en el .jsonl de pi)
    // el id es estable ante cualquier re-emision de historial tras un --continue; sin timestamp,
    // fallback hash+ocurrencia (mismo truco que la captura local-log legacy).
    public static string ComputeOutputId(string internalSessionId, long? timestampMs, string text,
        IDictionary<string, int> occurrences)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        if (timestampMs is not null) return $"pi:{internalSessionId}:{timestampMs}:{hash[..16]}";
        var occurrence = occurrences.TryGetValue(hash, out var seen) ? seen + 1 : 1;
        occurrences[hash] = occurrence;
        return $"pi:{internalSessionId}:{hash[..16]}:{occurrence}";
    }

    // Discrimina los eventos RPC que importan; linea no-JSON o tipo irrelevante => null.
    public static PiEvent? ParseEventLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            switch (ReadString(root, "type"))
            {
                case "agent_start" or "turn_start":
                    return new PiEvent(PiEventKind.TurnStarted);
                case "message_update" when root.TryGetProperty("assistantMessageEvent", out var ame) &&
                                           ame.ValueKind == JsonValueKind.Object:
                    return ParseAssistantMessageEvent(ame);
                case "message_end" when root.TryGetProperty("message", out var message) &&
                                        string.Equals(ReadString(message, "role"), "assistant", StringComparison.Ordinal):
                    var timestamp = ReadInt64(message, "timestamp");
                    if (string.Equals(ReadString(message, "stopReason"), "error", StringComparison.OrdinalIgnoreCase))
                        return new PiEvent(PiEventKind.AssistantError, TimestampMs: timestamp,
                            Reason: ReadString(message, "errorMessage") ?? "provider error");
                    var text = ExtractAssistantText(message);
                    return new PiEvent(PiEventKind.AssistantMessage, Text: text, TimestampMs: timestamp);
                // turn_end cierra solo una respuesta assistant+tools y agent_end solo una ejecucion
                // de bajo nivel: Pi aun puede continuar por tools, retry, compactacion o mensajes en
                // cola. Solo agent_settled garantiza que no queda ninguna continuacion automatica.
                case "agent_settled":
                    return new PiEvent(PiEventKind.TurnEnded);
                case "agent_end" or "auto_compaction_end":
                    return new PiEvent(PiEventKind.UsageRequested);
                case "auto_retry_start":
                    return new PiEvent(PiEventKind.RetryStarted, Reason: ReadString(root, "errorMessage"));
                case "auto_retry_end":
                    return new PiEvent(PiEventKind.RetryEnded,
                        Succeeded: root.TryGetProperty("success", out var retryOk) && retryOk.ValueKind == JsonValueKind.True,
                        Reason: ReadString(root, "finalError") ?? ReadString(root, "errorMessage"));
                case "response":
                    var success = root.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True;
                    var command = ReadString(root, "command");
                    var requestId = ReadString(root, "id");
                    if (success && command == "get_session_stats" && root.TryGetProperty("data", out var stats))
                        return new PiEvent(PiEventKind.UsageReceived, RequestId: requestId, ArgsJson: stats.GetRawText());
                    // `prompt` y `steer` tambien se acusan: su response es la UNICA prueba de que el
                    // turno llego al CLI. Sin ella, un prompt perdido al arrancar (o al reanudar con
                    // --continue) no se distingue de un agente que todavia esta pensando.
                    return success
                        ? command is "compact" or "set_model" or "prompt" or "steer"
                            ? new PiEvent(PiEventKind.CommandCompleted, Command: command, RequestId: requestId)
                            : null
                        : new PiEvent(PiEventKind.CommandFailed, Command: command,
                            Reason: ReadString(root, "error"), RequestId: requestId);
                case "tool_execution_start":
                {
                    var startTool = ReadString(root, "toolName") ?? ReadString(root, "tool");
                    var callId = ReadString(root, "toolCallId");
                    if (string.IsNullOrWhiteSpace(callId) && string.IsNullOrWhiteSpace(startTool)) return null;
                    return new PiEvent(PiEventKind.ToolStarted, ToolCallId: callId,
                        ToolName: startTool, Path: ReadPath(root),
                        Title: startTool, ArgsJson: ReadArgsJson(root));
                }
                case "tool_execution_update":
                {
                    var callId = ReadString(root, "toolCallId");
                    var partial = root.TryGetProperty("partialResult", out var pr)
                        ? (pr.ValueKind == JsonValueKind.String ? pr.GetString() : pr.GetRawText())
                        : ReadString(root, "partialResult");
                    return string.IsNullOrWhiteSpace(callId) && string.IsNullOrWhiteSpace(partial)
                        ? null
                        : new PiEvent(PiEventKind.ToolUpdated, ToolCallId: callId, Text: partial);
                }
                case "tool_execution_end":
                {
                    var successEnd = !root.TryGetProperty("success", out var endOk) || endOk.ValueKind != JsonValueKind.False;
                    var isError = root.TryGetProperty("isError", out var errFlag) && errFlag.ValueKind == JsonValueKind.True;
                    var result = root.TryGetProperty("result", out var endResult) ? endResult : default;
                    var endTool = ReadString(root, "toolName") ?? ReadString(root, "tool");
                    var callId = ReadString(root, "toolCallId");
                    string? resultText = null;
                    if (result.ValueKind == JsonValueKind.String) resultText = result.GetString();
                    else if (result.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        resultText = result.GetRawText();
                    return new PiEvent(PiEventKind.ToolEnded, ToolCallId: callId,
                        ToolName: endTool, Path: ReadPath(root), Diff: ReadDiff(result),
                        Succeeded: successEnd && !isError, Text: resultText);
                }
                default:
                    // extension_ui_request, queue_update y otros eventos sin efecto de estado.
                    return null;
            }
        }
        catch (JsonException) { return null; }
    }

    private static PiEvent? ParseAssistantMessageEvent(JsonElement ame)
    {
        var type = ReadString(ame, "type");
        var delta = ReadString(ame, "delta") ?? ReadString(ame, "text") ?? ReadString(ame, "thinking");
        return type switch
        {
            "text_start" or "text_delta" or "text_end"
                => new PiEvent(PiEventKind.MessageDelta, Stream: "agent", Text: delta, DeltaType: type),
            "thinking_start" or "thinking_delta" or "thinking_end"
                => new PiEvent(PiEventKind.MessageDelta, Stream: "reasoning", Text: delta, DeltaType: type),
            "toolcall_start" or "toolcall_delta" or "toolcall_end"
                // Generacion de argumentos, no ejecucion. Incluso con ToolCallId duplicaria los
                // args completos de ToolStarted o los mezclaria con el resultado de ToolUpdated.
                // Solo tool_execution_* publica herramientas (incluidos snapshots de ficheros).
                => null,
            _ => null
        };
    }

    private static string? ReadArgsJson(JsonElement root)
    {
        foreach (var name in new[] { "args", "arguments", "input", "params" })
        {
            if (!root.TryGetProperty(name, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String) return value.GetString();
            if (value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) return value.GetRawText();
        }
        return null;
    }

    private static string? ReadPath(JsonElement value)
    {
        if (ReadPathValue(value) is { Length: > 0 } path) return path;
        foreach (var name in new[] { "input", "args", "arguments", "params" })
            if (value.TryGetProperty(name, out var nested) && nested.ValueKind == JsonValueKind.Object && ReadPathValue(nested) is { Length: > 0 } nestedPath) return nestedPath;
        return null;
    }
    private static string? ReadPathValue(JsonElement value)
        => ReadString(value, "path") ?? ReadString(value, "file_path") ?? ReadString(value, "notebook_path");
    private static string? ReadDiff(JsonElement result)
        => result.ValueKind == JsonValueKind.Object && result.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Object
            ? ReadString(details, "diff") : ReadString(result, "diff");
    private static bool IsFileTool(string? name)
        => name?.Trim().ToLowerInvariant() is "edit" or "write" or "notebook_edit" or "notebookedit";

    public static string ExtractAssistantText(JsonElement message)
    {
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return "";
        return string.Join("\n", content.EnumerateArray()
            .Where(block => string.Equals(ReadString(block, "type"), "text", StringComparison.Ordinal))
            .Select(block => ReadString(block, "text"))
            .Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => Task.FromResult(ResolveExe() is not null);

    public Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit,
        CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".pi", "agent", "sessions");
        var sessions = NativeSessionFiles.ListJsonl(Key, root, limit * 2);
        if (!Directory.Exists(root)) return Task.FromResult<IReadOnlyList<NativeAgentSessionData>>([]);
        foreach (var native in sessions)
        {
            // Pi resume necesita session-dir, no id interno JSONL.
            var match = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .FirstOrDefault(file => Path.GetFileNameWithoutExtension(file).Contains(native.ExternalSessionId,
                    StringComparison.OrdinalIgnoreCase));
            if (match is not null) native.ExternalSessionId = Path.GetDirectoryName(match) ?? native.ExternalSessionId;
        }
        return Task.FromResult<IReadOnlyList<NativeAgentSessionData>>(sessions.Take(Math.Clamp(limit, 1, 100)).ToList());
    }

    public Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(
        string externalSessionId, CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".pi", "agent", "sessions");
        return Task.FromResult(NativeSessionFiles.ReadTranscript(root, externalSessionId));
    }

    public async Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
    {
        var cwd = ResolveWorkingDirectory(command.Worktree, command.Repo);
        var sessionDir = Path.Combine(SessionRootDir(), command.InternalSessionId);
        Directory.CreateDirectory(sessionDir);

        var session = new PiSession(command.InternalSessionId, sessionDir, cwd)
        {
            CurrentModel = command.Model
        };
        // A heartbeat can run as soon as SpawnLocked attaches the process, before the prompt ack.
        session.BeginTurn();
        session.Output = CreateOutputWriter(session);
        if (!_sessions.TryAdd(command.InternalSessionId, session))
            throw new InvalidOperationException($"Sesion pi ya activa: {command.InternalSessionId}.");

        var requestId = NewRequestId();
        Task<bool> ack;
        await session.Gate.WaitAsync(ct);
        try
        {
            SpawnLocked(session, cwd,
                BuildArguments(command.Model, sessionDir, command.Title, resume: false,
                    runtimeGuardPath: RuntimeGuardPath()));
            // El id de sesion (el dir) se conoce ya: se publica sin esperar ningun evento.
            await WithBusinessAsync((business, token) => business.OnSessionStartedAsync(new SessionStartedEvent
            {
                CorrelationId = command.CorrelationId,
                InternalSessionId = command.InternalSessionId,
                ExternalSessionId = sessionDir,
                Provider = "pi",
                StartedAt = DateTime.UtcNow
            }, token), ct);

            if (MapThinkingLevel(command.Thinking) is { } level)
                await session.WriteLineAsync(BuildSetThinkingLevelJson(level), ct);
            ack = session.RegisterCommand(requestId);
            await session.WriteLineAsync(BuildPromptJson(command.Input, command.Prompt, requestId), ct);
            session.CurrentAgentMessageId = $"pi-msg-{session.MessageOrdinal++}";
        }
        catch
        {
            session.ForgetCommand(requestId);
            _sessions.TryRemove(command.InternalSessionId, out _);
            session.KillProcess();
            throw;
        }
        finally { session.Gate.Release(); }

        // El gate se suelta ANTES de esperar: el acuse llega por el read loop, y bloquear el gate
        // durante la espera dejaria sin poder abortar una sesion que esta arrancando.
        try
        {
            await AwaitPromptAckAsync(session, requestId, ack, ct);
        }
        catch
        {
            // Una sesion arrancada cuyo prompt nunca llego al CLI no es una sesion: se queda mirando
            // sin encargo. Antes esto pasaba en silencio y el agente respondia "no tengo el mensaje
            // anterior en contexto"; ahora el arranque falla y se puede reintentar.
            _sessions.TryRemove(command.InternalSessionId, out _);
            session.KillProcess();
            throw;
        }

        if (session.TurnActive) await PublishStatusAsync(session, "Running", null, ct);
    }

    public async Task SendMessageAsync(SendMessageCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        var cwd = ResolveWorkingDirectory(sessionData.Worktree, sessionData.Repo);
        var session = _sessions.GetOrAdd(command.InternalSessionId, id =>
        {
            var s = new PiSession(id, sessionData.ExternalSessionId ?? "", cwd);
            s.Output = CreateOutputWriter(s);
            return s;
        });
        session.Output ??= CreateOutputWriter(session);
        var model = await ResolveModelAsync(sessionData.LlmTypeID, ct);
        var requestId = NewRequestId();
        Task<bool> ack;
        var spawned = false;
        await session.Gate.WaitAsync(ct);
        try
        {
            if (!session.IsProcessAlive())
            {
                // Idle-kill o API reiniciada: respawn con --continue sobre el session-dir persistido.
                // El modelo persistido en Owl manda sobre el que quedara grabado en el JSONL de pi.
                // Un ExternalSessionId que no sea un dir (sesion del runtime anterior) no es resumible.
                if (string.IsNullOrWhiteSpace(sessionData.ExternalSessionId) || !Directory.Exists(sessionData.ExternalSessionId))
                    throw new InvalidOperationException("La sesion no tiene session-dir de pi resumible.");
                SpawnLocked(session, cwd,
                    BuildArguments(model, sessionData.ExternalSessionId, title: null, resume: true,
                        runtimeGuardPath: RuntimeGuardPath()));
                session.CurrentModel = model;
                spawned = true;
            }
            else if (!string.IsNullOrWhiteSpace(model) &&
                     !string.Equals(session.CurrentModel, model, StringComparison.OrdinalIgnoreCase))
            {
                // owl_agent_model actualiza primero la fila de Owl. Antes del siguiente prompt se
                // refleja ese valor en el proceso RPC vivo, que de otro modo conservaria su modelo.
                await ApplyModelLockedAsync(session, model, ct);
            }

            if (MapThinkingLevel(sessionData.Thinking) is { } level)
                await session.WriteLineAsync(BuildSetThinkingLevelJson(level), ct);

            // Con turno activo `steer` encola tras las tools en curso; idle => turno nuevo con prompt.
            ack = session.RegisterCommand(requestId);
            var isSteer = session.TurnActive && command.Kind == "steer";
            session.BeginTurn();
            await session.WriteLineAsync(isSteer
                ? BuildSteerJson(command.Input, command.Message, requestId)
                // Pi decides atomically whether to start or queue. Its runtime can still be busy
                // after an older database status or a concurrent settlement was observed.
                : BuildPromptJson(command.Input, command.Message, requestId, "followUp"), ct);
        }
        catch
        {
            session.ForgetCommand(requestId);
            throw;
        }
        finally { session.Gate.Release(); }

        // Resume tras un idle-kill: `--continue` recarga toda la transcripcion antes de aceptar nada,
        // asi que el acuse puede tardar. Esperarlo es lo que convierte "la sesion paso a Failed sin
        // decir nada" en el error real que devolvio pi.
        await AwaitPromptAckAsync(session, requestId, ack, ct, spawned);

        if (session.TurnActive) await PublishStatusAsync(session, "Running", null, ct);
    }

    /// <summary>
    /// Espera el <c>response</c> con el que pi acusa un <c>prompt</c>/<c>steer</c>. Es la unica
    /// confirmacion de que el turno llego al CLI: sin ella la sesion queda viva pero sin encargo, que
    /// es como se perdia el prompt inicial. Un acuse negativo trae el error de pi y sale tal cual.
    /// </summary>
    private async Task AwaitPromptAckAsync(PiSession session, string requestId, Task<bool> ack,
        CancellationToken ct, bool resumed = false)
    {
        var timeout = resumed ? ResumePromptAck : PromptAck;
        try
        {
            var completed = await Task.WhenAny(ack, Task.Delay(timeout, ct));
            if (completed != ack)
            {
                session.ForgetCommand(requestId);
                throw new TimeoutException(
                    $"pi no acuso el prompt en {timeout.TotalSeconds:0} s (sesion {session.InternalSessionId}); " +
                    "el turno no llego al CLI.");
            }

            await ack;
        }
        catch (OperationCanceledException)
        {
            session.ForgetCommand(requestId);
            throw;
        }
    }

    private static string NewRequestId() => $"owl-{Guid.NewGuid():N}";

    public async Task CompactSessionAsync(CompactSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(command.InternalSessionId, out var session) || !session.IsProcessAlive())
            throw new InvalidOperationException("Pi debe estar cargado para compactar.");
        try
        {
            await session.Gate.WaitAsync(ct);
            try
            {
                if (session.TurnActive) throw new InvalidOperationException("Pi tiene un turno activo.");
                if (session.PendingCompaction is not null)
                    throw new InvalidOperationException("Ya hay una compactacion de Pi en curso.");
                session.PendingCompaction = command;
                await session.WriteLineAsync("{\"type\":\"compact\"}", ct);
            }
            finally { session.Gate.Release(); }
        }
        catch (Exception ex)
        {
            session.PendingCompaction = null;
            await PublishCompactionAsync(command, "failed", ex.Message, CancellationToken.None);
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
                try
                {
                    await session.Gate.WaitAsync(ct);
                    try { await session.WriteLineAsync(BuildAbortJson(), ct); }
                    finally { session.Gate.Release(); }
                    await Task.WhenAny(session.TurnDone.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Abort pi fallo sesion={Session}; se mata el proceso.",
                        command.InternalSessionId);
                }
            }
        }
        RemoveAndKill(command.InternalSessionId);
        await PublishStatusForIdAsync(command.InternalSessionId, sessionData.ExternalSessionId,
            "Stopped", "detenida por usuario", ct);
    }

    public IReadOnlyList<ReconcileSessionItem> SnapshotActiveSessions()
        => _sessions.Values.Where(s => s.IsProcessAlive()).Select(s => new ReconcileSessionItem
        {
            InternalSessionId = s.InternalSessionId,
            ExternalSessionId = s.SessionDir,
            Status = s.TurnActive || s.Gate.CurrentCount == 0 ? "running" : "idle"
        }).ToList();

    public Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - idleAfter;
        foreach (var session in _sessions.Values)
            if (!session.TurnActive && session.LastActivityUtc < cutoff)
            {
                _logger.LogInformation("Sesion pi {Session} idle desde {Since:o}; proceso liberado.",
                    session.InternalSessionId, session.LastActivityUtc);
                RemoveAndKill(session.InternalSessionId);
            }
        return Task.CompletedTask;
    }

    // ============================ proceso / read loop ============================

    private void SpawnLocked(PiSession session, string cwd, IReadOnlyList<string> args)
    {
        var exe = ResolveExe()
            ?? throw new FileNotFoundException("pi no esta disponible en PATH ni en Agents:PiExePath.");
        var process = Process.Start(AgentCliLauncher.CreatePsi(exe, args, cwd))
            ?? throw new InvalidOperationException("No se pudo iniciar pi.");
        session.Attach(process);
        session.ReaderTask = ReadLoopAsync(session, process);
        session.StderrTask = ReadStderrAsync(session, process);
        _logger.LogInformation("pi iniciado pid={Pid} sesion={Session} resume={Resume}.",
            process.Id, session.InternalSessionId, args.Contains("--continue"));
    }

    private async Task ReadLoopAsync(PiSession session, Process process)
    {
        try
        {
            while (!_disposing && await process.StandardOutput.ReadLineAsync() is { } line)
            {
                var ui = PiExtensionUi.Parse(line);
                if (ui is not null)
                {
                    if (ui.ExpectsResponse) DispatchExtensionUi(session, ui);
                    continue;
                }
                try { await HandleEventAsync(session, ParseEventLine(line)); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fallo procesando evento pi sesion={Session}.", session.InternalSessionId);
                }
            }
        }
        catch (Exception ex) when (!_disposing)
        {
            _logger.LogWarning(ex, "Lectura stdout pi interrumpida sesion={Session}.", session.InternalSessionId);
        }

        _freeformFollowUp.TryRemove(session.InternalSessionId, out _);
        _questions?.AbandonSession(session.InternalSessionId, "pi cli exited");
        var abnormal = session.TurnActive && !session.PendingStop && !_disposing;
        var pendingCompaction = session.PendingCompaction;
        session.PendingCompaction = null;
        session.EndTurn();
        _sessions.TryRemove(new KeyValuePair<string, PiSession>(session.InternalSessionId, session));
        if (pendingCompaction is not null)
            await PublishCompactionAsync(pendingCompaction, "failed", "pi cli exited", CancellationToken.None);
        if (abnormal)
            await PublishStatusAsync(session, "Failed", "pi cli exited", CancellationToken.None);
    }

    internal async Task HandleEventAsync(PiSession session, PiEvent? evt)
    {
        switch (evt?.Kind)
        {
            case PiEventKind.TurnStarted:
                session.PendingUsageSettlement = null;
                // Transiciones repetidas no re-notifican: Business compara con el estado previo.
                session.BeginTurn();
                session.CurrentAgentMessageId = $"pi-msg-{session.MessageOrdinal++}";
                await PublishStatusAsync(session, "Running", null, CancellationToken.None);
                break;

            case PiEventKind.MessageDelta:
                await HandleMessageDeltaAsync(session, evt);
                break;

            case PiEventKind.AssistantMessage:
                session.RecordAssistantSuccess();
                // Sella el mensaje de agente con el texto canonico (sufijo); no cambia ComputeOutputId.
                // Un turno puede traer VARIOS message_end (texto, tool, texto): al sellar se rota el
                // id para que el siguiente tramo abra su propio mensaje en vez de caer en uno sellado.
                var messageId = session.CurrentAgentMessageId ??
                                ComputeOutputId(session.InternalSessionId, evt.TimestampMs, evt.Text ?? "",
                                    session.OutputOccurrences);
                session.CurrentAgentMessageId = null;
                if (!session.PublishedOutputs.Add(messageId + ":seal")) break;
                if (session.Output is not null)
                    await session.Output.Seal(messageId, "agent", canonico: evt.Text);
                else if (!string.IsNullOrWhiteSpace(evt.Text))
                {
                    var sourceId = ComputeOutputId(session.InternalSessionId, evt.TimestampMs, evt.Text!,
                        session.OutputOccurrences);
                    if (!session.PublishedOutputs.Add(sourceId)) break;
                    await WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(new SessionOutputEvent
                    {
                        InternalSessionId = session.InternalSessionId,
                        ExternalSessionId = session.SessionDir,
                        Seq = 0,
                        SourceEventId = sourceId,
                        Stream = "agent",
                        Chunk = evt.Text!.TrimEnd(),
                        MessageId = messageId,
                        Phase = "final",
                        Ts = DateTime.UtcNow
                    }, ct), CancellationToken.None);
                }
                break;

            case PiEventKind.TurnEnded:
                var failure = session.PendingProviderError;
                session.EndTurn();
                if (session.PendingStop) break; // StopSessionAsync publica Stopped y mata el proceso.
                var settlement = new UsageSettlement(failure is null ? "Idle" : "Failed", failure);
                session.PendingUsageSettlement = settlement;
                await RequestUsageAsync(session);
                if (session.UsageRequests.Count == 0) await CompleteUsageSettlementAsync(session, settlement);
                else _ = CompleteUsageSettlementAfterTimeoutAsync(session, settlement);
                break;

            case PiEventKind.AssistantError:
            {
                var reason = Truncate(evt.Reason ?? "provider error");
                var errorMessageId = session.CurrentAgentMessageId ?? $"pi-error-{session.MessageOrdinal++}";
                session.CurrentAgentMessageId = null;
                if (session.Output is not null)
                    await session.Output.Seal(errorMessageId, "agent", $"Provider error: {reason}", "Provider error");
                session.RecordProviderError(reason);
                _logger.LogWarning("Pi provider error pending settlement sesion={Session}: {Reason}",
                    session.InternalSessionId, reason);
                break;
            }

            case PiEventKind.RetryStarted:
                session.BeginRetry();
                _logger.LogInformation("Pi retry started sesion={Session}: {Reason}", session.InternalSessionId, evt.Reason);
                break;

            case PiEventKind.RetryEnded:
                session.EndRetry(evt.Succeeded, evt.Reason);
                _logger.LogInformation("Pi retry ended sesion={Session} success={Success}: {Reason}",
                    session.InternalSessionId, evt.Succeeded, evt.Reason);
                break;

            case PiEventKind.CommandCompleted:
            {
                if (session.TryCompleteCommand(evt.RequestId)) break;
                if (string.Equals(evt.Command, "compact", StringComparison.OrdinalIgnoreCase))
                {
                    await RequestUsageAsync(session);
                    var pending = session.PendingCompaction;
                    session.PendingCompaction = null;
                    if (pending is not null)
                        await PublishCompactionAsync(pending, "completed", null, CancellationToken.None);
                }
                break;
            }

            case PiEventKind.UsageRequested:
                await RequestUsageAsync(session);
                break;
            case PiEventKind.UsageReceived:
                if (evt.RequestId is null || !session.UsageRequests.Remove(evt.RequestId)) break;
                using (var stats = JsonDocument.Parse(evt.ArgsJson!))
                {
                    var usage = ProviderUsageParser.Pi(stats.RootElement, session.InternalSessionId, evt.RequestId);
                    if (UsagePublisher is { } publish) await publish(usage, CancellationToken.None);
                    else await WithBusinessAsync((business, ct) => business.PublishSessionUsageAsync(usage, ct), CancellationToken.None);
                }
                if (session.UsageRefreshPending)
                {
                    session.UsageRefreshPending = false;
                    await RequestUsageAsync(session);
                }
                if (session.UsageRequests.Count == 0 && session.PendingUsageSettlement is { } pendingSettlement)
                    await CompleteUsageSettlementAsync(session, pendingSettlement);
                break;

            case PiEventKind.ToolStarted:
            {
                if (!string.IsNullOrWhiteSpace(evt.ToolCallId))
                {
                    IReadOnlyList<string> paths = IsFileTool(evt.ToolName) && !string.IsNullOrWhiteSpace(evt.Path)
                        ? [evt.Path!]
                        : PiCommandFilePaths.IsCommandTool(evt.ToolName)
                            ? PiCommandFilePaths.Extract(evt.ArgsJson, session.Cwd)
                            : [];
                    // Acotado y fuera de este hilo: estamos en el bucle que lee stdout de pi, y una
                    // lectura colgada lo detendria con la tuberia llena.
                    var befores = await FileSnapshotReader.ReadManyAsync(session.Cwd, paths);
                    for (var i = 0; i < paths.Count; i++)
                        if (befores[i].IsAvailable)
                            session.RememberTool(evt.ToolCallId!, paths[i], befores[i].Text);
                }

                // Fila tool part para cualquier herramienta salvo las de fichero: esas ya se ven como
                // cambios (stream files) con su diff, y una fila extra solo duplicaria la edicion.
                var toolMsgId = evt.ToolCallId ?? $"tool-{session.MessageOrdinal++}";
                if (session.Output is not null && !IsFileTool(evt.ToolName))
                    await session.Output.PublishTool(toolMsgId, AgentToolRows.StreamFor(evt.ToolName),
                        ComposeToolTitle(evt.ToolName, evt.Path, evt.ArgsJson),
                        AgentToolRows.Cap(evt.ArgsJson), phase: "part");
                break;
            }

            case PiEventKind.ToolUpdated when !string.IsNullOrWhiteSpace(evt.ToolCallId) && !string.IsNullOrEmpty(evt.Text):
                session.Output?.AppendDetail(evt.ToolCallId!, evt.Text!);
                break;

            case PiEventKind.ToolEnded:
            {
                var toolMsgId = evt.ToolCallId ?? $"tool-end-{session.MessageOrdinal++}";
                var todo = _options.Todos.Enabled && PiRpivTodoExtractor.Matches(evt.ToolName)
                    ? PiRpivTodoExtractor.Extract(evt.Text)
                    : null;
                if (session.Output is not null && !IsFileTool(evt.ToolName))
                    await session.Output.PublishTool(toolMsgId, AgentToolRows.StreamFor(evt.ToolName),
                        ComposeToolTitle(evt.ToolName, evt.Path, null),
                        AgentToolRows.WithStatus(evt.Text, evt.Succeeded), phase: "final");
                if (todo is not null && session.Output is not null)
                    await PublishPiTodoAsync(session, toolMsgId, todo);

                List<PiFileSnapshot> snapshots = [];
                var hadSnapshot = !string.IsNullOrWhiteSpace(evt.ToolCallId) &&
                    session.TryTakeTools(evt.ToolCallId!, out snapshots);
                if (!hadSnapshot && IsFileTool(evt.ToolName) && !string.IsNullOrWhiteSpace(evt.Path))
                    snapshots = [new PiFileSnapshot(evt.Path!, null)];
                if (snapshots.Count == 0 || !evt.Succeeded) break;
                await PublishPiFileChangesAsync(session, evt.ToolCallId, snapshots, hadSnapshot, evt.Diff);
                break;
            }

            case PiEventKind.CommandFailed:
            {
                if (evt.Command == "get_session_stats")
                {
                    if (evt.RequestId is { } request) session.UsageRequests.Remove(request);
                    session.UsageRefreshPending = false;
                    _logger.LogDebug("Pi usage not supported/available session={Session}", session.InternalSessionId);
                    if (session.PendingUsageSettlement is { } failedSettlement)
                        await CompleteUsageSettlementAsync(session, failedSettlement);
                    break;
                }
                _logger.LogWarning("pi rpc {Command} fallo sesion={Session}: {Error}",
                    evt.Command, session.InternalSessionId, evt.Reason);
                // El prompt lleva requestId desde que el acuse se espera, asi que TryFailCommand
                // acierta: aun asi hay que degradar la sesion, porque el turno pedido no va a ocurrir.
                var isPrompt = evt.Command is "prompt" or "steer";
                var released = session.TryFailCommand(evt.RequestId, evt.Reason ?? "pi rpc command failed");
                if (released && !isPrompt) break;
                if (!released && string.Equals(evt.Command, "compact", StringComparison.OrdinalIgnoreCase))
                {
                    var pending = session.PendingCompaction;
                    session.PendingCompaction = null;
                    if (pending is not null)
                        await PublishCompactionAsync(pending, "failed", Truncate(evt.Reason ?? "compact failed"),
                            CancellationToken.None);
                }
                if (isPrompt)
                {
                    session.EndTurn();
                    await PublishStatusAsync(session, "Failed", Truncate(evt.Reason ?? "prompt failed"),
                        CancellationToken.None);
                }
                break;
            }
        }
    }

    private Task HandleMessageDeltaAsync(PiSession session, PiEvent evt)
    {
        var stream = string.IsNullOrWhiteSpace(evt.Stream) ? "agent" : evt.Stream!;
        if (stream is not ("agent" or "reasoning")) return Task.CompletedTask;
        var messageId = session.CurrentAgentMessageId ?? (session.CurrentAgentMessageId = $"pi-msg-{session.MessageOrdinal++}");
        if (string.IsNullOrEmpty(evt.Text)) return Task.CompletedTask;
        // text_* / thinking_*: deltas al stream correspondiente.
        if (evt.DeltaType is "text_end" or "thinking_end") return Task.CompletedTask;
        session.Output?.AppendDelta(messageId + (stream == "reasoning" ? ":thinking" : ""), stream, evt.Text!);
        return Task.CompletedTask;
    }

    private async Task ReadStderrAsync(PiSession session, Process process)
    {
        try
        {
            while (!_disposing && await process.StandardError.ReadLineAsync() is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (line.StartsWith("OWL_PI_PROVIDER_ERROR ", StringComparison.Ordinal))
                        _logger.LogWarning("pi network failure sesion={Session}: {Diagnostic}", session.InternalSessionId, line);
                    else
                        _logger.LogDebug("pi[{Session}]: {Line}", session.InternalSessionId, line);
                }
        }
        catch { /* proceso muerto */ }
    }

    // ============================ helpers ============================

    // Comando -> se muestra el comando tal cual ("Ejecutado npm test"); resto -> "nombre · sujeto".
    private static string ComposeToolTitle(string? toolName, string? path, string? argsJson)
    {
        var name = toolName ?? "tool";
        if (AgentToolRows.StreamFor(toolName) == AgentToolRows.Command)
        {
            var command = ExtractCommandArg(argsJson);
            if (!string.IsNullOrWhiteSpace(command)) return AgentToolRows.SingleLine(command);
        }
        return string.IsNullOrWhiteSpace(path) ? name : $"{name} · {AgentToolRows.SingleLine(path, 120)}";
    }

    // El shell de pi manda los argumentos como JSON: interesa `command`/`cmd`/`script`.
    private static string? ExtractCommandArg(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson) || !argsJson.TrimStart().StartsWith('{')) return argsJson;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            foreach (var name in new[] { "command", "cmd", "script", "input" })
                if (doc.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
                    return value.GetString();
        }
        catch (JsonException) { /* argumentos no-JSON: se muestra el nombre */ }
        return null;
    }

    private static async Task ApplyModelLockedAsync(PiSession session, string model, CancellationToken ct)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var completion = session.RegisterCommand(requestId);
        try
        {
            await session.WriteLineAsync(BuildSetModelJson(model, requestId), ct);
            await completion.WaitAsync(TimeSpan.FromSeconds(30), ct);
            session.CurrentModel = model;
        }
        finally
        {
            session.ForgetCommand(requestId);
        }
    }

    private SessionOutputWriter CreateOutputWriter(PiSession session)
        => new(session.InternalSessionId, session.SessionDir, "pi",
            (evt, token) => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(evt, ct), token),
            _logger);

    private void RemoveAndKill(string internalSessionId)
    {
        _freeformFollowUp.TryRemove(internalSessionId, out _);
        _questions?.AbandonSession(internalSessionId, "pi process stopped");
        if (_sessions.TryRemove(internalSessionId, out var session)) session.KillProcess();
    }

    private void DispatchExtensionUi(PiSession session, PiExtensionUiRequest request) =>
        _ = Task.Run(() => HandleExtensionUiAsync(session, request));

    private async Task HandleExtensionUiAsync(PiSession session, PiExtensionUiRequest request)
    {
        string? questionId = null;
        try
        {
            if (_freeformFollowUp.TryGetValue(session.InternalSessionId, out var stashed) &&
                request.Method is "input" or "editor")
            {
                _freeformFollowUp.TryRemove(session.InternalSessionId, out _);
                await WriteUiAsync(session, PiExtensionUi.BuildResponse(request.Id, value: stashed));
                return;
            }
            _freeformFollowUp.TryRemove(session.InternalSessionId, out _);

            if (_questions is null)
            {
                _logger.LogError("Pi pidio un dialogo sin coordinador; se cancela {Id}.", request.Id);
                await WriteUiAsync(session, PiExtensionUi.BuildResponse(request.Id, cancelled: true));
                return;
            }

            var lease = _questions.Register(PiExtensionUi.ToRegistration(session.InternalSessionId, request));
            if (!lease.Created) return;
            questionId = lease.Question.QuestionRequestId;
            var delivery = await lease.Delivery.ConfigureAwait(false);
            if (delivery.Kind == AgentQuestionDeliveryKind.Lost) return;
            var native = PiExtensionUi.ToNative(request, delivery);
            if (native.StashFreeform is not null)
                _freeformFollowUp[session.InternalSessionId] = native.StashFreeform;
            else if (native.ClearStash)
                _freeformFollowUp.TryRemove(session.InternalSessionId, out _);
            if (native.Json.Length == 0) return;
            await WriteUiAsync(session, native.Json);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fallo respondiendo extension_ui sesion={Session} id={Id}.",
                session.InternalSessionId, request.Id);
            if (questionId is not null) _questions?.NoteDeliveryFailed(questionId, ex.Message);
        }
    }

    private async Task WriteUiAsync(PiSession session, string json)
    {
        if (!session.IsProcessAlive()) throw new IOException("pi stdin cerrado");
        await session.Gate.WaitAsync(CancellationToken.None);
        try
        {
            if (!session.IsProcessAlive()) throw new IOException("pi stdin cerrado");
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

    private string SessionRootDir()
        => AgentRuntimePaths.PiSessionRoot(_options.PiSessionRootDir, _options.DataDirectory);

    private static string RuntimeGuardPath()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "pi-runtime", "owl-pi-runtime-guard.ts");
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException("No se encontro el guard obligatorio del runtime Pi.", path);
    }

    private string? ResolveExe()
        => _resolvedExe ??= AgentCliLauncher.ResolveExe(_options.PiExePath,
            OperatingSystem.IsWindows() ? ["pi.cmd", "pi.exe"] : ["pi"],
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "pi.cmd"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "pnpm", "pi.CMD"),
                @"C:\nvm4w\nodejs\pi.cmd"
            ]);

    private static string ResolveWorkingDirectory(string? worktree, string repo)
    {
        var cwd = Path.GetFullPath(!string.IsNullOrWhiteSpace(worktree) ? worktree! : repo);
        if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"No existe cwd pi: {cwd}");
        return cwd;
    }

    private async Task PublishPiTodoAsync(PiSession session, string messageId, AgentTodoSnapshot snapshot)
    {
        try
        {
            if (TodoPublisher is not null)
            {
                await TodoPublisher(session.InternalSessionId, messageId, snapshot, CancellationToken.None);
                return;
            }
            await WithBusinessAsync((business, ct) =>
                business.PublishSessionTodoAsync(session.InternalSessionId, messageId, snapshot, ct),
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo guardar la lista de tareas sesion={Session}", session.InternalSessionId);
        }
    }

    private async Task PublishPiFileChangesAsync(PiSession session, string? toolCallId,
        IReadOnlyList<PiFileSnapshot> snapshots, bool hadSnapshot, string? providedDiff)
    {
        var afters = await FileSnapshotReader.ReadManyAsync(session.Cwd, snapshots.Select(item => item.Path).ToList());
        var payloads = new List<SessionFileChangePayload>();
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];
            if (!afters[i].IsAvailable) continue;
            var after = afters[i].Text;
            if (hadSnapshot && snapshot.Before == after) continue;
            if (!hadSnapshot && snapshot.Before is null && after is null) continue;
            var kind = hadSnapshot
                ? snapshot.Before is null ? "add" : after is null ? "delete" : "update"
                : after is null ? "delete" : "update";
            var diff = snapshots.Count == 1 && !string.IsNullOrWhiteSpace(providedDiff)
                ? providedDiff!
                : SessionFileChangeNormalizer.CreateUnifiedDiff(snapshot.Path, snapshot.Before, after, kind);
            payloads.Add(new SessionFileChangePayload { Path = snapshot.Path, Kind = kind, Diff = diff });
        }
        if (payloads.Count == 0) return;
        var toolId = toolCallId;
        if (string.IsNullOrWhiteSpace(toolId))
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(string.Join('\n', payloads.Select(item => item.Path + item.Diff)))));
            toolId = hash[..16];
        }
        await WithBusinessAsync((business, ct) => business.PublishSessionFileChangesAsync(
            session.InternalSessionId, $"pi:{session.InternalSessionId}:{toolId}", payloads, session.Cwd, ct),
            CancellationToken.None);
    }

    private async Task PublishStatusAsync(PiSession session, string status, string? reason, CancellationToken ct)
    {
        await session.StatusGate.WaitAsync(ct);
        try { await PublishStatusForIdAsync(session.InternalSessionId, session.SessionDir, status, reason, ct); }
        finally { session.StatusGate.Release(); }
    }

    private Task PublishCompactionAsync(CompactSessionCommand command, string status, string? reason,
        CancellationToken ct)
        => WithBusinessAsync((business, token) => business.PublishSessionCompactionAsync(new SessionCompactionEvent
        {
            InternalSessionId = command.InternalSessionId, OperationId = command.OperationId,
            Status = status, Reason = reason, Ts = DateTime.UtcNow
        }, token), ct);

    private Task PublishStatusForIdAsync(string internalSessionId, string? agentId, string status,
        string? reason, CancellationToken ct)
        => StatusPublisher is { } publisher ? publisher(internalSessionId, status, reason)
        : WithBusinessAsync((business, token) => business.OnSessionStatusChangedAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = internalSessionId,
            ExternalSessionId = agentId,
            Status = status,
            Reason = reason,
            Ts = DateTime.UtcNow
        }, token), ct);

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

    private static long? ReadInt64(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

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

    private async Task CompleteUsageSettlementAfterTimeoutAsync(PiSession session, UsageSettlement settlement)
    {
        // Keep stdout consuming RPC responses; an older Pi without stats cannot delay Idle forever.
        await Task.Delay(TimeSpan.FromSeconds(2));
        try { await CompleteUsageSettlementAsync(session, settlement); }
        catch (Exception ex) { _logger.LogWarning(ex, "Pi usage settlement failed session={Session}", session.InternalSessionId); }
    }

    private async Task CompleteUsageSettlementAsync(PiSession session, UsageSettlement settlement)
    {
        if (_disposing) return;
        await session.StatusGate.WaitAsync();
        try
        {
            if (_disposing || session.PendingStop || session.TurnActive ||
                !ReferenceEquals(Interlocked.CompareExchange(ref session.PendingUsageSettlement, null, settlement), settlement)) return;
            await PublishStatusForIdAsync(session.InternalSessionId, session.SessionDir,
                settlement.Status, settlement.Reason, CancellationToken.None);
        }
        finally { session.StatusGate.Release(); }
    }

    internal sealed record UsageSettlement(string Status, string? Reason);

    private async Task RequestUsageAsync(PiSession session)
    {
        if (UsageRequester is { } request) { await request(session); return; }
        if (!session.IsProcessAlive() || session.PendingStop) return;
        if (session.UsageRequests.Count > 0)
        {
            if (DateTime.UtcNow - session.UsageRequestedAt <= TimeSpan.FromSeconds(2))
            { session.UsageRefreshPending = true; return; }
            session.UsageRequests.Clear(); // a lost/unsupported response must not suppress future captures
            session.UsageRefreshPending = false;
        }
        var id = "owl-usage-" + Guid.NewGuid().ToString("N");
        // Never await the response on the stdout reader: it must consume that same response.
        await session.Gate.WaitAsync();
        try
        {
            session.UsageRequests.Add(id);
            session.UsageRequestedAt = DateTime.UtcNow;
            await session.WriteLineAsync(JsonSerializer.Serialize(new { type = "get_session_stats", id }), CancellationToken.None);
        }
        catch (Exception ex)
        {
            session.UsageRequests.Remove(id);
            _logger.LogDebug(ex, "Pi usage unavailable session={Session}", session.InternalSessionId);
        }
        finally { session.Gate.Release(); }
    }

    internal sealed class PiSession(string internalSessionId, string sessionDir, string cwd)
    {
        public HashSet<string> UsageRequests { get; } = new(StringComparer.Ordinal);
        public DateTime UsageRequestedAt { get; set; }
        public bool UsageRefreshPending { get; set; }
        public UsageSettlement? PendingUsageSettlement;
        public SemaphoreSlim StatusGate { get; } = new(1, 1);
        public string InternalSessionId { get; } = internalSessionId;
        public string SessionDir { get; } = sessionDir;
        public string Cwd { get; } = cwd;
        public SessionOutputWriter? Output { get; set; }
        public string? CurrentAgentMessageId { get; set; }
        public string? CurrentModel { get; set; }
        public int MessageOrdinal;
        public string? PendingProviderError { get; private set; }
        public bool Retrying { get; private set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Dictionary<string, int> OutputOccurrences { get; } = new(StringComparer.Ordinal);
        public HashSet<string> PublishedOutputs { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<PiFileSnapshot>> fileTools = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> pendingCommands = new(StringComparer.Ordinal);
        public Task? ReaderTask { get; set; }
        public Task? StderrTask { get; set; }
        public volatile bool TurnActive;
        public volatile bool PendingStop;
        public CompactSessionCommand? PendingCompaction { get; set; }
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;
        public TaskCompletionSource<bool> TurnDone { get; private set; } = CreateTcs();

        public void RememberTool(string id, string path, string? before)
        {
            if (!fileTools.TryGetValue(id, out var list))
                fileTools[id] = list = [];
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (list.Exists(item => item.Path.Equals(path, comparison))) return;
            list.Add(new PiFileSnapshot(path, before));
        }

        public bool TryTakeTools(string id, out List<PiFileSnapshot> snapshots)
        {
            if (fileTools.Remove(id, out var list) && list.Count > 0)
            {
                snapshots = list;
                return true;
            }
            snapshots = [];
            return false;
        }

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
            var stdin = _stdin ?? throw new InvalidOperationException("Proceso pi no iniciado.");
            return stdin.WriteLineAsync(json.AsMemory(), ct);
        }

        public void BeginTurn()
        {
            // Retry and queued prompts share the active run and its completion signal.
            if (!TurnActive) PendingProviderError = null;
            if (TurnDone.Task.IsCompleted) TurnDone = CreateTcs();
            TurnActive = true;
            LastActivityUtc = DateTime.UtcNow;
        }

        public void EndTurn()
        {
            TurnActive = false;
            Retrying = false;
            LastActivityUtc = DateTime.UtcNow;
            TurnDone.TrySetResult(true);
        }

        public void RecordProviderError(string reason)
        {
            PendingProviderError = reason;
        }

        public void RecordAssistantSuccess() => PendingProviderError = null;

        public void BeginRetry()
        {
            Retrying = true;
            TurnActive = true;
            LastActivityUtc = DateTime.UtcNow;
        }

        public void EndRetry(bool succeeded, string? reason)
        {
            Retrying = false;
            if (succeeded) PendingProviderError = null;
            else if (!string.IsNullOrWhiteSpace(reason)) PendingProviderError = reason;
        }

        public Task<bool> RegisterCommand(string requestId)
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!pendingCommands.TryAdd(requestId, completion))
                throw new InvalidOperationException($"Peticion pi duplicada: {requestId}.");
            return completion.Task;
        }

        public bool TryCompleteCommand(string? requestId)
            => !string.IsNullOrWhiteSpace(requestId) && pendingCommands.TryRemove(requestId, out var completion) &&
               completion.TrySetResult(true);

        public bool TryFailCommand(string? requestId, string reason)
            => !string.IsNullOrWhiteSpace(requestId) && pendingCommands.TryRemove(requestId, out var completion) &&
               completion.TrySetException(new InvalidOperationException(reason));

        public void ForgetCommand(string requestId)
            => pendingCommands.TryRemove(requestId, out _);

        public void KillProcess()
        {
            var process = _process;
            _process = null;
            _stdin = null;
            if (process is null) return;
            // El exe es un shim .cmd => arbol cmd->node: kill SIEMPRE con entireProcessTree.
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }

        private static TaskCompletionSource<bool> CreateTcs()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public enum PiEventKind
{
    TurnStarted, AssistantMessage, AssistantError, TurnEnded, RetryStarted, RetryEnded, CommandCompleted, CommandFailed,
    ToolStarted, ToolUpdated, ToolEnded, MessageDelta, UsageRequested, UsageReceived
}

public sealed record PiEvent(PiEventKind Kind, string? Text = null, long? TimestampMs = null,
    string? Command = null, string? Reason = null, string? RequestId = null,
    string? ToolCallId = null, string? ToolName = null,
    string? Path = null, string? Diff = null, bool Succeeded = false,
    string? Stream = null, string? DeltaType = null, string? Title = null, string? ArgsJson = null);

public sealed record PiFileSnapshot(string Path, string? Before);
