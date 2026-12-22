using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Contracts.Codex;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Core.Services.Codex;

// El contrato comun de sesion vive en IAgentProvider. Lo que queda aqui es la superficie ESPECIFICA de
// Codex (navegacion de threads del host y overloads por threadId), que no forma parte del contrato de
// proveedor y por eso no la ve ni el runtime ni el Business.
public interface ICodexAppServerSessionManager : IAgentProvider
{
    Task<IReadOnlyList<CodexSessionData>> ListRecentSessionsAsync(int limit = 10, CancellationToken ct = default);
    Task LoadSessionAsync(string threadId, CancellationToken ct = default);
    Task<CodexSessionDetailData> GetSessionDetailAsync(string threadId, CancellationToken ct = default);
    Task<GetSessionFileChangesRs> GetSessionFileChangesAsync(string threadId, CancellationToken ct = default);
    Task<GetCodexSessionChangesRs> GetSessionChangesAsync(string threadId, string? cursor, CancellationToken ct = default);
    Task SendThreadMessageAsync(string threadId, string message, CancellationToken ct = default);
    Task StopThreadAsync(string threadId, CancellationToken ct = default);
    Task SendMessageAsync(SendMessageCommand command, string threadId,
        CancellationToken ct = default);
    Task StopSessionAsync(StopSessionCommand command, string threadId, CancellationToken ct = default);
}

// One long-lived app-server process multiplexes all local Codex threads over JSONL stdio.
// Existing AgentSession persistence/API contracts remain the compatibility boundary while Codex
// sessions stop depending on el runtime anterior. ExternalSessionId temporarily stores the Codex thread id.
public sealed class CodexAppServerSessionManager : ICodexAppServerSessionManager,
    IAgentNativeSessionBrowser, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly BaseTypes.Options.AgentRuntimeOptions _options;
    private readonly ILogger<CodexAppServerSessionManager> _logger;
    private readonly IAgentQuestionCoordinator? _questions;
    private readonly OrderedEventQueue<Notification> _notifications;
    private sealed record Notification(string Method, JsonElement Message);
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _admissionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _activeThreadTurns = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, SessionState> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _threadSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _subscribedThreads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _closingThreads = new(StringComparer.Ordinal);
    private Process? _process;
    private StreamWriter? _stdin;
    private Task? _readerTask;
    private Task? _stderrTask;
    private string? _resolvedExe;
    private long _nextRequestId;
    private bool _disposing;
    private string _quotaScope = Guid.NewGuid().ToString("N");
    private readonly ConcurrentDictionary<string, byte> _usageObservedSessions = new(StringComparer.Ordinal);
    private BaseTypes.Entities.Agents.ProviderLimitsData? _latestLimits;
    private long _lastActivityTicks = DateTime.UtcNow.Ticks;
    internal DateTime LastActivityUtc
    {
        get => new(Interlocked.Read(ref _lastActivityTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastActivityTicks, value.Ticks);
    }
    internal Func<Process, CodexProcessHealth.Snapshot?> ProcessHealthInspector { get; set; } = CodexProcessHealth.Capture;
    internal Func<SessionUsageChangedEvent, CancellationToken, Task>? UsagePublisher { get; init; }
    internal Func<SessionStatusChangedEvent, CancellationToken, Task>? StatusPublisher { get; init; }
    internal Func<IReadOnlyCollection<string>, BaseTypes.Entities.Agents.ProviderLimitsData, CancellationToken, Task>? LimitsPublisher { get; init; }

    public CodexAppServerSessionManager(IServiceScopeFactory scopes,
        IOptions<BaseTypes.Options.AgentRuntimeOptions> options,
        ILogger<CodexAppServerSessionManager> logger,
        IAgentQuestionCoordinator? questions = null)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
        _questions = questions;
        _notifications = new(async notification =>
        {
            try { await HandleNotificationAsync(notification.Method, notification.Message); }
            catch (Exception ex) { _logger.LogError(ex, "Fallo procesando evento codex app-server."); }
        }, notification => 512L + notification.Message.GetRawText().Length * 2L,
            ex => _logger.LogError(ex, "Codex notification queue failed."));
    }

    public string Key => "codex";

    public IReadOnlyList<string> Aliases { get; } = [];

    public AgentProviderCapabilities Capabilities { get; } = new()
    {
        SupportsResume = true,              // el thread persiste en el app-server
        SupportsSteering = true,            // turn/steer sobre el turno activo
        SupportsFileChanges = true,
        SupportsUsageReporting = true,      // thread/tokenUsage/updated persistido como snapshot
        SupportsImages = true,
        SupportsFollowUp = true,
        SupportsManualCompaction = true,
        SupportsSessionListing = true,      // thread/list nativo de Codex
        SupportsReconcile = true,
        // Liberar cada thread terminado; el barrido del host queda como proteccion adicional.
        SupportsIdleSweep = true,
        ThinkingLevels = ["low", "medium", "high", "xhigh", "max", "ultra", "ultracode"],
        ThinkingNote = "turn.effort; el app-server ignora los ids que no reconoce."
    };

    public static bool IsCodexProvider(string? provider)
        => string.Equals(provider?.Trim(), "codex", StringComparison.OrdinalIgnoreCase);

    // thread/resume es idempotente en la practica: el app-server rechaza con -32600 si ese thread
    // ya tiene writer en ESTE proceso (o un lock de otro app-server sobre el mismo fichero).
    public static bool IsThreadAlreadyLoadedError(string? message)
        => !string.IsNullOrWhiteSpace(message) &&
           message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase);

    // ============================ contrato IAgentProvider ============================

    // El threadId de Codex vive en AgentSession.ExternalSessionId: resolverlo aqui es lo que permite
    // que el runtime trate a Codex igual que al resto de proveedores.
    public Task SendMessageAsync(SendMessageCommand command,
        BaseTypes.Entities.Agents.AgentSessionData session, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(session.ExternalSessionId))
            throw new AgentException(AgentErrorCodes.ExternalSessionMissing,
                "La sesion no tiene thread Codex asociado todavia.");
        return SendMessageAsync(command, session.ExternalSessionId!, ct);
    }

    public async Task StopSessionAsync(StopSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData session, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(session.ExternalSessionId))
        {
            await StopSessionAsync(command, session.ExternalSessionId!, ct);
            return;
        }

        // Una Queued antigua sin thread nativo no puede recibir thread/interrupt.
        // Antes devolviamos Task.CompletedTask y quedaba Queued para siempre.
        // Solo una orden de stop explicita + mas de 24h sin thread permite
        // la transicion; nunca hacerlo en heartbeat ni sobre arranques recientes.
        if (!IsStaleQueuedWithoutThread(session, DateTime.UtcNow)) return;
        await PublishStatusEventAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = command.InternalSessionId,
            Status = "Stopped",
            Reason = "stale queued session explicitly stopped (no Codex thread)",
            Ts = DateTime.UtcNow
        }, ct);
    }

    public static bool IsStaleQueuedWithoutThread(
        BaseTypes.Entities.Agents.AgentSessionData session, DateTime utcNow)
        => session.Status == BaseTypes.Enums.Agents.SessionStatus.Queued
           && string.IsNullOrWhiteSpace(session.ExternalSessionId)
           && session.CreatedAt != default
           && session.CreatedAt < utcNow.AddDays(-1);

    // Solo se reportan los threads con turno activo. Un thread sin turno NO es "idle" reconciliable:
    // el app-server lo conserva y su sesion puede estar ya Completed en DB; publicarlo como idle la
    // devolveria a Idle en cada heartbeat.
    public IReadOnlyList<ReconcileSessionItem> SnapshotActiveSessions()
        => _sessions.Values
            .Where(state => !string.IsNullOrWhiteSpace(state.ActiveTurnId))
            .Select(state => new ReconcileSessionItem
            {
                InternalSessionId = state.InternalSessionId,
                ExternalSessionId = state.ThreadId,
                Status = "running",
                Provider = Key,
                Cwd = state.Cwd
            })
            .ToList();

    public async Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default)
    {
        await _admissionGate.WaitAsync(ct);
        try
        {
            await ReleaseIdleThreadsAsync(ct);
            await _lifecycleGate.WaitAsync(ct);
            try
            {
                if (_process is null || !_pending.IsEmpty || !_activeThreadTurns.IsEmpty
                    || _sessions.Values.Any(state => state.ActiveTurnId is not null)
                    || DateTime.UtcNow - LastActivityUtc < idleAfter) return;

                _logger.LogInformation("Liberando app-server Codex inactivo pid={Pid}, sesiones={Sessions}, ultima actividad={LastActivity:o}.",
                    _process.Id, _sessions.Count, LastActivityUtc);
                StopProcess();
                _sessions.Clear();
                _threadSessions.Clear();
                _subscribedThreads.Clear();
                // Esperar los lectores evita que el EOF del host anterior falle turnos del siguiente.
                try
                {
                    await Task.WhenAll(new[] { _readerTask, _stderrTask }.OfType<Task>())
                        .WaitAsync(TimeSpan.FromSeconds(5), ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Codex stdio termino al liberar el host inactivo.");
                }
            }
            finally { _lifecycleGate.Release(); }
        }
        finally { _admissionGate.Release(); }
    }

    // ---- IAgentNativeSessionBrowser: threads del host expuestos de forma agnostica ----

    public async Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit,
        CancellationToken ct = default)
    {
        var threads = await ListRecentSessionsAsync(limit, ct);
        return threads.Select(thread => new NativeAgentSessionData
        {
            Provider = Key,
            ExternalSessionId = thread.ThreadId,
            Title = thread.Name,
            Preview = thread.Preview,
            Cwd = thread.Cwd,
            CreatedAt = thread.CreatedAt,
            UpdatedAt = thread.UpdatedAt,
            Status = thread.Status
        }).ToList();
    }

    public Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default)
        => LoadSessionAsync(externalSessionId, ct);

    public async Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(
        string externalSessionId, CancellationToken ct = default)
    {
        var detail = await GetSessionDetailAsync(externalSessionId, ct);
        return detail.Messages.Select(message => new NativeSessionTranscriptItem(
            message.Id, message.Role, message.Text, message.Detail)).ToList();
    }

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => _options.CodexAppServerEnabled && await ResolveExeAsync(ct) is not null;

    public async Task<IReadOnlyList<CodexSessionData>> ListRecentSessionsAsync(
        int limit = 10, CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        var result = await SendRequestAsync("thread/list", new
        {
            limit = Math.Clamp(limit, 1, 100),
            archived = false,
            sortKey = "recency_at"
        }, ct);
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            return [];

        return data.EnumerateArray().Select(thread => new CodexSessionData
        {
            ThreadId = ReadString(thread, "id") ?? "",
            Name = ReadString(thread, "name"),
            Preview = ReadString(thread, "preview") ?? "",
            Cwd = ReadString(thread, "cwd") ?? "",
            CreatedAt = ReadUnixDate(thread, "createdAt"),
            UpdatedAt = ReadUnixDate(thread, "updatedAt"),
            Status = thread.TryGetProperty("status", out var status)
                ? ReadString(status, "type") ?? "notLoaded"
                : "notLoaded"
        }).Where(thread => thread.ThreadId.Length > 0).ToList();
    }

    public Task LoadSessionAsync(string threadId, CancellationToken ct = default)
        => RunWithAdmissionAsync(async () =>
        {
            if (string.IsNullOrWhiteSpace(threadId))
                throw new ArgumentException("ThreadId es obligatorio.", nameof(threadId));
            await ResumeThreadAsync(threadId.Trim(), ct);
        }, () => _activeThreadTurns.ContainsKey(threadId.Trim()), ct);

    public async Task<CodexSessionDetailData> GetSessionDetailAsync(
        string threadId, CancellationToken ct = default)
    {
        var thread = await ReadThreadAsync(threadId, ct);
        var messages = new List<CodexChatMessageData>();
        if (thread.TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array)
        {
            var sequence = 0;
            foreach (var turn in turns.EnumerateArray())
            {
                var turnId = ReadString(turn, "id") ?? "turn";
                if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var item in items.EnumerateArray())
                {
                    var type = ReadString(item, "type");
                    var itemId = ReadString(item, "id") ?? (++sequence).ToString();
                    if (string.Equals(type, "userMessage", StringComparison.Ordinal))
                    {
                        var text = ReadUserMessage(item);
                        if (!string.IsNullOrWhiteSpace(text))
                            messages.Add(new CodexChatMessageData
                            {
                                Id = $"{turnId}:{itemId}:user",
                                Role = "user",
                                Text = text
                            });
                    }
                    else if (string.Equals(type, "agentMessage", StringComparison.Ordinal))
                    {
                        var text = ReadString(item, "text");
                        if (!string.IsNullOrWhiteSpace(text))
                            messages.Add(new CodexChatMessageData
                            {
                                Id = $"{turnId}:{itemId}:agent",
                                Role = "agent",
                                Text = text
                            });
                    }
                    else if (string.Equals(type, "reasoning", StringComparison.Ordinal))
                    {
                        // Cada summaryIndex es una actualización independiente del ThinkingLabel.
                        var parts = ReadReasoningSummaryParts(item);
                        for (var i = 0; i < parts.Count; i++)
                            messages.Add(new CodexChatMessageData
                            {
                                Id = $"{turnId}:{itemId}:summary:{i}",
                                Role = "reasoning-summary",
                                Text = parts[i]
                            });
                    }
                    else if (ReadToolItem(type, item) is { } tool)
                        messages.Add(new CodexChatMessageData
                        {
                            Id = $"{turnId}:{itemId}:{tool.Role}",
                            Role = tool.Role,
                            Text = tool.Title,
                            Detail = tool.Detail
                        });
                }
            }
        }

        return new CodexSessionDetailData
        {
            ThreadId = ReadString(thread, "id") ?? threadId.Trim(),
            Name = ReadString(thread, "name"),
            Preview = ReadString(thread, "preview") ?? "",
            Cwd = ReadString(thread, "cwd") ?? "",
            Status = ReadThreadStatus(thread),
            Messages = messages
        };
    }

    /// <summary>Extrae las secciones del resumen legible; nunca reasoning.text crudo.</summary>
    private static IReadOnlyList<string> ReadReasoningSummaryParts(JsonElement item)
    {
        if (!item.TryGetProperty("summary", out var summary)) return [];
        if (summary.ValueKind == JsonValueKind.String)
            return string.IsNullOrWhiteSpace(summary.GetString()) ? [] : [summary.GetString()!];
        if (summary.ValueKind != JsonValueKind.Array) return [];
        var parts = new List<string>();
        foreach (var part in summary.EnumerateArray())
        {
            var text = part.ValueKind == JsonValueKind.String
                ? part.GetString()
                : part.ValueKind == JsonValueKind.Object ? ReadString(part, "text") : null;
            // Mantener el índice de la sección, incluso cuando llega vacía.
            parts.Add(text?.Trim() ?? "");
        }
        return parts;
    }

    public async Task<GetCodexSessionChangesRs> GetSessionChangesAsync(
        string threadId, string? cursor, CancellationToken ct = default)
        => CodexSessionChangeCalculator.Create(await GetSessionDetailAsync(threadId, ct), cursor);

    public async Task<GetSessionFileChangesRs> GetSessionFileChangesAsync(string threadId, CancellationToken ct = default)
    {
        var thread = await ReadThreadAsync(threadId, ct);
        var changes = new List<BaseTypes.Entities.Agents.SessionFileChangeData>();
        if (!thread.TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array) return new();
        var cwd = ReadString(thread, "cwd");
        var timestamp = ReadUnixDate(thread, "updatedAt");
        long seq = 0;
        foreach (var turn in turns.EnumerateArray())
        {
            if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
            foreach (var item in items.EnumerateArray())
            {
                if (!string.Equals(ReadString(item, "type"), "fileChange", StringComparison.Ordinal)) continue;
                foreach (var raw in ReadFileChanges(item))
                {
                    var change = SessionFileChangeNormalizer.Normalize(raw.Path, raw.Kind, raw.Diff, cwd);
                    changes.Add(new BaseTypes.Entities.Agents.SessionFileChangeData
                    {
                        Seq = ++seq, Path = change.Path, Kind = change.Kind, Diff = change.Diff, Ts = timestamp
                    });
                }
            }
        }
        return new GetSessionFileChangesRs { Changes = changes };
    }

    public Task SendThreadMessageAsync(string threadId, string message, CancellationToken ct = default)
        => RunWithAdmissionAsync(() => SendThreadMessageCoreAsync(threadId, message, ct),
            () => _activeThreadTurns.ContainsKey(threadId.Trim()), ct);

    private async Task SendThreadMessageCoreAsync(
        string threadId, string message, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(message))
            throw new ArgumentException("El mensaje es obligatorio.", nameof(message));

        var thread = await ReadThreadAsync(threadId, ct);
        if (string.Equals(ReadThreadStatus(thread), "notLoaded", StringComparison.Ordinal))
        {
            await ResumeThreadAsync(threadId.Trim(), ct);
            thread = await ReadThreadAsync(threadId, ct);
        }

        var activeTurnId = FindActiveTurnId(thread);
        if (activeTurnId is not null)
        {
            await SendRequestAsync("turn/steer", new
            {
                threadId = threadId.Trim(),
                input = new[] { new { type = "text", text = message.Trim() } },
                expectedTurnId = activeTurnId
            }, ct);
            return;
        }

        // Un thread aun cargado puede estar cerrandose tras el turno anterior.
        await ResumeThreadAsync(threadId.Trim(), ct);
        var result = await SendRequestAsync("turn/start", new
        {
            threadId = threadId.Trim(),
            input = new[] { new { type = "text", text = message.Trim() } }
        }, ct);
        _activeThreadTurns[threadId.Trim()] = ReadRequiredString(result, "turn", "id");
    }

    public async Task StopThreadAsync(string threadId, CancellationToken ct = default)
    {
        var thread = await ReadThreadAsync(threadId, ct);
        var activeTurnId = FindActiveTurnId(thread);
        if (activeTurnId is null) return;
        await SendRequestAsync("turn/interrupt", new
        {
            threadId = threadId.Trim(),
            turnId = activeTurnId
        }, ct);
    }

    private async Task<JsonElement> ReadThreadAsync(string threadId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(threadId))
            throw new ArgumentException("ThreadId es obligatorio.", nameof(threadId));
        await EnsureStartedAsync(ct);
        var result = await SendRequestAsync("thread/read", new
        {
            threadId = threadId.Trim(),
            includeTurns = true
        }, ct);
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("thread", out var thread) && thread.ValueKind == JsonValueKind.Object)
            return thread.Clone();
        throw new InvalidOperationException("Respuesta codex app-server sin thread.");
    }

    public Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
        => RunWithAdmissionAsync(() => StartSessionCoreAsync(command, ct), () => false, ct);

    private async Task StartSessionCoreAsync(StartSessionCommand command, CancellationToken ct)
    {
        if (!_options.CodexAppServerEnabled)
            throw new InvalidOperationException("Codex app-server está deshabilitado.");

        await EnsureStartedAsync(ct);
        var cwd = ResolveWorkingDirectory(command);
        var startParams = new Dictionary<string, object?>
        {
            ["cwd"] = cwd,
            ["approvalPolicy"] = "never",
            // thread/start keeps the legacy kebab-case enum; turn/start uses SandboxPolicy camelCase.
            ["sandbox"] = "danger-full-access",
            ["serviceName"] = "owlcore"
        };
        if (!string.IsNullOrWhiteSpace(command.Model)) startParams["model"] = command.Model;

        var result = await SendRequestAsync("thread/start", startParams, ct);
        var threadId = ReadRequiredString(result, "thread", "id");
        _subscribedThreads[threadId] = 0;
        var state = CreateSessionState(command.InternalSessionId, threadId, cwd);
        _sessions[command.InternalSessionId] = state;
        _threadSessions[threadId] = command.InternalSessionId;

        if (!string.IsNullOrWhiteSpace(command.Title))
        {
            try
            {
                await SendRequestAsync("thread/name/set",
                    new { threadId, name = command.Title.Trim() }, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Codex no pudo nombrar thread {ThreadId}.", threadId);
            }
        }

        await WithBusinessAsync((business, token) => business.OnSessionStartedAsync(new SessionStartedEvent
        {
            CorrelationId = command.CorrelationId,
            InternalSessionId = command.InternalSessionId,
            ExternalSessionId = threadId,
            Provider = command.Provider,
            StartedAt = DateTime.UtcNow
        }, token), ct);

        using var firstInput = AgentRichInput.MaterializeCodex(command.Input, command.Prompt);
        var turnParams = BuildTurnParams(threadId, firstInput.Blocks, cwd, command.Model, command.Thinking);
        var turnResult = await SendRequestAsync("turn/start", turnParams, ct);
        state.ActiveTurnId = ReadRequiredString(turnResult, "turn", "id");
        _activeThreadTurns[threadId] = state.ActiveTurnId;
        await PublishStatusAsync(state, "Running", null, ct);
    }

    public Task SendMessageAsync(SendMessageCommand command, string threadId, CancellationToken ct = default)
        => RunWithAdmissionAsync(() => SendMessageCoreAsync(command, threadId, ct),
            () => _sessions.TryGetValue(command.InternalSessionId, out var state) && state.ActiveTurnId is not null, ct);

    private async Task SendMessageCoreAsync(SendMessageCommand command, string threadId,
        CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        var state = await EnsureSessionAsync(command.InternalSessionId, threadId, ct);
        using var input = AgentRichInput.MaterializeCodex(command.Input, command.Message);
        if (!string.IsNullOrWhiteSpace(state.ActiveTurnId))
        {
            await SendRequestAsync("turn/steer", new
            {
                threadId,
                input = input.Blocks,
                expectedTurnId = state.ActiveTurnId
            }, ct);
            return;
        }

        var turnParams = BuildTurnParams(threadId, input.Blocks, state.Cwd ?? "", model: null,
            effort: null);
        var result = await SendRequestAsync("turn/start", turnParams, ct);
        state.ActiveTurnId = ReadRequiredString(result, "turn", "id");
        _activeThreadTurns[threadId] = state.ActiveTurnId;
        await PublishStatusAsync(state, "Running", null, ct);
    }

    public Task CompactSessionAsync(CompactSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData session, CancellationToken ct = default)
        => RunWithAdmissionAsync(() => CompactSessionCoreAsync(command, session, ct),
            () => false, ct);

    private async Task CompactSessionCoreAsync(CompactSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData session, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(session.ExternalSessionId))
            throw new AgentException(AgentErrorCodes.ExternalSessionMissing, "La sesión no tiene thread Codex asociado.");
        try
        {
            await EnsureStartedAsync(ct);
            await EnsureSessionAsync(command.InternalSessionId, session.ExternalSessionId, ct);
            await SendRequestAsync("thread/compact/start", new { threadId = session.ExternalSessionId }, ct);
            await PublishCompactionAsync(command, "completed", null, ct);
        }
        catch (Exception ex)
        {
            await PublishCompactionAsync(command, "failed", ex.Message, CancellationToken.None);
            throw;
        }
    }

    public async Task StopSessionAsync(StopSessionCommand command, string threadId, CancellationToken ct = default)
    {
        await EnsureStartedAsync(ct);
        var state = await EnsureSessionAsync(command.InternalSessionId, threadId, ct);
        if (string.IsNullOrWhiteSpace(state.ActiveTurnId))
        {
            await PublishStatusAsync(state, "Stopped", "detenida por usuario", ct);
            return;
        }

        await SendRequestAsync("turn/interrupt",
            new { threadId, turnId = state.ActiveTurnId }, ct);
    }

    private SessionState CreateSessionState(string internalSessionId, string threadId, string? cwd = null)
    {
        var state = new SessionState(internalSessionId, threadId, cwd);
        state.Output = new SessionOutputWriter(internalSessionId, threadId, "codex",
            (evt, token) => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(evt, ct), token),
            _logger);
        return state;
    }

    private async Task ResumeThreadAsync(string threadId, CancellationToken ct)
    {
        if (_closingThreads.TryGetValue(threadId, out var closing))
            await closing.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        try
        {
            await SendRequestAsync("thread/resume", new { threadId }, ct);
        }
        catch (InvalidOperationException ex) when (IsThreadAlreadyLoadedError(ex.Message))
        {
            _logger.LogDebug("Codex thread {ThreadId} ya tenia writer; se reutiliza.", threadId);
        }
        _subscribedThreads[threadId] = 0;
    }

    private async Task<SessionState> EnsureSessionAsync(string internalSessionId, string threadId,
        CancellationToken ct)
    {
        if (_sessions.TryGetValue(internalSessionId, out var existing)) return existing;
        await ResumeThreadAsync(threadId, ct);
        var state = CreateSessionState(internalSessionId, threadId);
        _sessions[internalSessionId] = state;
        _threadSessions[threadId] = internalSessionId;
        return state;
    }

    public static object MapSandboxPolicy() => new { type = "dangerFullAccess" };

    private static Dictionary<string, object?> BuildTurnParams(string threadId, IReadOnlyList<object> input,
        string? cwd, string? model, string? effort)
    {
        var result = new Dictionary<string, object?>
        {
            ["threadId"] = threadId,
            ["input"] = input,
            ["approvalPolicy"] = "never",
            ["sandboxPolicy"] = MapSandboxPolicy()
        };
        if (!string.IsNullOrWhiteSpace(cwd)) result["cwd"] = cwd;
        if (!string.IsNullOrWhiteSpace(model)) result["model"] = model;
        if (!string.IsNullOrWhiteSpace(effort)) result["effort"] = effort;
        return result;
    }

    private static string ResolveWorkingDirectory(StartSessionCommand command)
    {
        var cwd = !string.IsNullOrWhiteSpace(command.Worktree) ? command.Worktree! : command.Repo;
        cwd = Path.GetFullPath(cwd);
        if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"No existe cwd Codex: {cwd}");
        return cwd;
    }

    private async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (IsProcessAlive()) return;
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (IsProcessAlive()) return;
            var exe = await ResolveExeAsync(ct)
                ?? throw new FileNotFoundException("codex.exe no está disponible en PATH ni en Agents:CodexExePath.");
            var psi = AgentCliLauncher.CreatePsi(exe, [], Environment.CurrentDirectory);
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--listen");
            psi.ArgumentList.Add("stdio://");
            // El valor por defecto del CLI conserva MCP/terminales 30 min tras unsubscribe.
            // Solo afecta al app-server propio; los historiales se reanudan con thread/resume.
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("thread_unload_delay_secs=0");
            _process = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar codex app-server.");
            _stdin = _process.StandardInput;
            _stdin.AutoFlush = true;
            _readerTask = ReadLoopAsync(_process);
            _stderrTask = ReadStderrAsync(_process);

            await SendRequestAsync("initialize", new
            {
                clientInfo = new { name = "owlcore", title = "OwlCore", version = "1.0.0" }
            }, ct);
            await SendNotificationAsync("initialized", new { }, ct);
            _logger.LogInformation("Codex app-server iniciado pid={Pid}.", _process.Id);
        }
        catch
        {
            StopProcess();
            throw;
        }
        finally { _lifecycleGate.Release(); }
    }

    private bool IsProcessAlive() => _process is { HasExited: false } && _stdin is not null;

    private async Task RunWithAdmissionAsync(Func<Task> action, Func<bool> isSteering, CancellationToken ct)
    {
        await _admissionGate.WaitAsync(ct);
        try
        {
            if (!_options.CodexAppServerEnabled)
                throw new InvalidOperationException("Codex app-server está deshabilitado.");
            await EnsureStartedAsync(ct);
            await CheckProcessHealthAsync(isSteering(), ct);
            await action();
        }
        finally { _admissionGate.Release(); }
    }

    internal async Task CheckProcessHealthAsync(bool steering, CancellationToken ct)
    {
        var process = _process;
        if (process is null) return;
        CodexProcessHealth.Snapshot? health;
        try { health = ProcessHealthInspector(process); }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo medir el arbol del app-server Codex.");
            return;
        }
        if (health is null) return;
        var active = Math.Max(_activeThreadTurns.Count, _sessions.Values.Count(state => state.ActiveTurnId is not null));
        _logger.LogInformation("Codex health pid={Pid} children={Children} descendants={Descendants} handles={Handles} workingSet={WorkingSet} activeTurns={ActiveTurns} loadedSessions={LoadedSessions}.",
            health.ProcessId, health.DirectChildren, health.Descendants, health.Handles, health.WorkingSet, active, _sessions.Count);
        if (_options.CodexMaxDescendantProcesses <= 0 || health.Descendants < _options.CodexMaxDescendantProcesses)
            return;
        if (active > 0 || !_pending.IsEmpty)
        {
            if (steering) return;
            throw new InvalidOperationException($"Codex app-server process limit reached ({health.Descendants} descendants). Active turns are preserved; wait for them to finish before starting another turn.");
        }

        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(process, _process) || !_pending.IsEmpty || !_activeThreadTurns.IsEmpty
                || _sessions.Values.Any(state => state.ActiveTurnId is not null))
                throw new InvalidOperationException("Codex app-server is busy; retry the new turn after current work finishes.");
            _logger.LogWarning("Recycling idle Codex app-server pid={Pid}, descendants={Descendants}.", health.ProcessId, health.Descendants);
            StopProcess();
            _sessions.Clear();
            _threadSessions.Clear();
            _subscribedThreads.Clear();
            _activeThreadTurns.Clear();
            try
            {
                await Task.WhenAll(new[] { _readerTask, _stderrTask }.OfType<Task>())
                    .WaitAsync(TimeSpan.FromSeconds(5), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Codex old stdio readers ended while recycling the idle process.");
            }
        }
        finally { _lifecycleGate.Release(); }
        await EnsureStartedAsync(ct);
    }

    private async Task<JsonElement> SendRequestAsync(string method, object parameters, CancellationToken ct)
    {
        if (_stdin is null) throw new InvalidOperationException("Codex app-server no esta iniciado.");
        LastActivityUtc = DateTime.UtcNow;
        var id = Interlocked.Increment(ref _nextRequestId);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, completion)) throw new InvalidOperationException("Id JSON-RPC duplicado.");
        try
        {
            await WriteMessageAsync(new { method, id, @params = parameters }, ct);
            var message = await completion.Task.WaitAsync(TimeSpan.FromMinutes(2), ct);
            if (message.TryGetProperty("error", out var error))
                throw new InvalidOperationException($"codex app-server {method}: {error.GetRawText()}");
            return message.TryGetProperty("result", out var result) ? result.Clone() : default;
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private Task SendNotificationAsync(string method, object parameters, CancellationToken ct)
        => WriteMessageAsync(new { method, @params = parameters }, ct);

    private async Task WriteMessageAsync(object message, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new InvalidOperationException("Codex app-server no esta iniciado.");
        var json = JsonSerializer.Serialize(message);
        await _writeGate.WaitAsync(ct);
        try { await stdin.WriteLineAsync(json.AsMemory(), ct); }
        finally { _writeGate.Release(); }
    }

    private async Task ReadLoopAsync(Process process)
    {
        Exception? failure = null;
        try
        {
            while (!_disposing && await process.StandardOutput.ReadLineAsync() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    await DispatchMessageAsync(doc.RootElement);
                }
                catch (JsonException ex) { _logger.LogWarning(ex, "JSON invalido de codex app-server."); }
                catch (Exception ex) { _logger.LogError(ex, "Fallo procesando evento codex app-server."); }
            }
            if (!_disposing) failure = new IOException("codex app-server cerro stdout.");
        }
        catch (Exception ex) when (!_disposing) { failure = ex; }
        finally
        {
            if (failure is not null && ReferenceEquals(process, _process))
            {
                foreach (var pending in _pending.Values) pending.TrySetException(failure);
                await _notifications.DrainAsync();
                await FailActiveSessionsAsync(failure.Message);
            }
        }
    }

    internal async Task DispatchMessageAsync(JsonElement message)
    {
        if (message.TryGetProperty("id", out var idElement) &&
            idElement.ValueKind == JsonValueKind.Number &&
            idElement.TryGetInt64(out var id))
        {
            if (message.TryGetProperty("method", out var serverMethod) &&
                string.Equals(serverMethod.GetString(), CodexUserInputProtocol.Method, StringComparison.Ordinal))
            {
                var copy = message.Clone();
                _ = Task.Run(() => HandleUserInputRequestAsync(copy));
            }
            else if (message.TryGetProperty("method", out _))
                await HandleServerRequestAsync(message.Clone());
            else if (_pending.TryGetValue(id, out var pending))
                pending.TrySetResult(message.Clone());
            return;
        }
        if (message.TryGetProperty("method", out var methodElement))
        {
            var method = methodElement.GetString() ?? "";
            if (message.TryGetProperty("params", out var parameters)
                && ReadString(parameters, "threadId") is { } threadId)
            {
                // No depender de la cola SQL para desbloquear un resume ni proteger un turno nuevo.
                if (method == "thread/closed") CompleteThreadRelease(threadId);
                else if (method == "turn/started" && parameters.TryGetProperty("turn", out var turn)
                    && ReadString(turn, "id") is { } turnId)
                    _activeThreadTurns[threadId] = turnId;
            }
            _notifications.Enqueue(new(method, message.Clone()));
        }
    }

    private async Task HandleServerRequestAsync(JsonElement message)
    {
        var method = message.GetProperty("method").GetString() ?? "";
        var id = message.GetProperty("id").GetInt64();
        object result = method switch
        {
            "item/commandExecution/requestApproval" or "item/fileChange/requestApproval"
                => new { decision = "acceptForSession" },
            _ => new { decision = "decline" }
        };
        _logger.LogWarning("Codex app-server solicito {Method}; OwlCore respondio automaticamente.", method);
        await WriteMessageAsync(new { id, result }, CancellationToken.None);
    }

    internal async Task HandleNotificationAsync(string method, JsonElement message)
    {
        LastActivityUtc = DateTime.UtcNow;
        if (!message.TryGetProperty("params", out var parameters)) return;
        switch (method)
        {
            case "account/rateLimits/updated":
                var limits = ProviderUsageParser.CodexLimits(parameters, _quotaScope);
                _latestLimits = limits;
                await PublishObservedLimitsAsync(_usageObservedSessions.Keys.ToArray(), limits);
                break;
            case "thread/tokenUsage/updated":
                if (ReadString(parameters, "threadId") is { } usageThread &&
                    _threadSessions.TryGetValue(usageThread, out var usageSession))
                {
                    var usage = ProviderUsageParser.Codex(parameters, usageSession);
                    if (UsagePublisher is { } publishUsage) await publishUsage(usage, CancellationToken.None);
                    else await WithBusinessAsync((business, ct) => business.PublishSessionUsageAsync(usage, ct), CancellationToken.None);
                    if (_usageObservedSessions.TryAdd(usageSession, 0) && _latestLimits is { } observedLimits)
                        await PublishObservedLimitsAsync([usageSession], observedLimits);
                }
                break;
            case "item/agentMessage/delta":
                BufferAgentDelta(parameters);
                break;
            case "item/reasoning/summaryTextDelta" or "item/reasoning/summaryDelta":
                BufferReasoningDelta(parameters, summary: true);
                break;
            case "item/reasoning/delta" or "item/reasoning/textDelta":
                BufferReasoningDelta(parameters);
                break;
            case "item/reasoning/summaryPartAdded":
                // Delimita secciones; el item snapshot ya contiene las partes del resumen.
                break;
            case "item/commandExecution/outputDelta":
                BufferCommandOutputDelta(parameters);
                break;
            case "item/started":
                await HandleItemStartedAsync(parameters);
                break;
            case "item/completed":
                if (parameters.TryGetProperty("item", out var completedItem) &&
                    ReadString(completedItem, "type") == "contextCompaction")
                    await InvalidateContextAsync(parameters);
                await CompleteItemAsync(parameters);
                break;
            case "thread/compacted":
                await InvalidateContextAsync(parameters);
                break;
            case "turn/completed":
                await CompleteTurnAsync(parameters);
                break;
            case "serverRequest/resolved":
                AbandonResolvedServerRequest(parameters);
                break;
        }
    }

    private Task PublishObservedLimitsAsync(IReadOnlyCollection<string> sessions,
        BaseTypes.Entities.Agents.ProviderLimitsData limits)
    {
        if (sessions.Count == 0) return Task.CompletedTask;
        return LimitsPublisher is { } publish
            ? publish(sessions, limits, CancellationToken.None)
            : WithBusinessAsync((business, ct) => business.PublishProviderLimitsAsync(sessions, limits, ct), CancellationToken.None);
    }

    private async Task InvalidateContextAsync(JsonElement parameters)
    {
        if (ReadString(parameters, "threadId") is not { } thread ||
            !_threadSessions.TryGetValue(thread, out var session)) return;
        var usage = new SessionUsageChangedEvent
        {
            InternalSessionId = session, ProviderTurnId = ReadString(parameters, "turnId"),
            Source = "codex.contextCompaction", EventId = ProviderUsageParser.Fingerprint(parameters),
            CounterKind = "context", Kind = "context", ContextKind = "last-model-response",
            ObservedAt = DateTime.UtcNow, Ts = DateTime.UtcNow
        };
        if (UsagePublisher is { } publish) await publish(usage, CancellationToken.None);
        else await WithBusinessAsync((business, ct) => business.PublishSessionUsageAsync(usage, ct), CancellationToken.None);
    }

    private void AbandonResolvedServerRequest(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        var requestId = ReadString(parameters, "requestId") ?? ReadString(parameters, "id");
        if (threadId is null || requestId is null || !_threadSessions.TryGetValue(threadId, out var internalId))
            return;
        _questions?.AbandonCorrelation(internalId, requestId, "codex serverRequest/resolved");
    }

    private async Task HandleUserInputRequestAsync(JsonElement message)
    {
        var request = CodexUserInputProtocol.Parse(message);
        if (request is null) return;
        string? questionId = null;
        try
        {
            if (request.ThreadId is null || !_threadSessions.TryGetValue(request.ThreadId, out var internalId))
            {
                await WriteRawAsync(CodexUserInputProtocol.BuildError(request.Id,
                    "No hay sesion Owl para este thread"), CancellationToken.None);
                return;
            }
            if (_questions is null)
            {
                await WriteRawAsync(CodexUserInputProtocol.BuildError(request.Id,
                    "Preguntas interactivas no disponibles"), CancellationToken.None);
                return;
            }
            if (request.Questions.Count == 0)
            {
                await WriteRawAsync(CodexUserInputProtocol.BuildError(request.Id,
                    "requestUserInput sin preguntas"), CancellationToken.None);
                return;
            }
            var lease = _questions.Register(CodexUserInputProtocol.ToRegistration(internalId, request));
            if (!lease.Created) return;
            questionId = lease.Question.QuestionRequestId;
            var delivery = await lease.Delivery.ConfigureAwait(false);
            if (delivery.Kind == AgentQuestionDeliveryKind.Lost) return;
            var json = delivery.Kind == AgentQuestionDeliveryKind.Cancel
                ? CodexUserInputProtocol.BuildError(request.Id, "User cancelled the question")
                : CodexUserInputProtocol.BuildResult(request.Id, CodexUserInputProtocol.ToAnswerMap(request, delivery));
            await WriteRawAsync(json, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Fallo respondiendo requestUserInput id={Id}.", request.Id);
            if (questionId is not null) _questions?.NoteDeliveryFailed(questionId, ex.Message);
            try
            {
                await WriteRawAsync(CodexUserInputProtocol.BuildError(request.Id, "No se pudo entregar la respuesta"),
                    CancellationToken.None);
            }
            catch (Exception writeEx)
            {
                _logger.LogDebug(writeEx, "Codex ya no acepta la respuesta de requestUserInput {Id}.", request.Id);
            }
        }
    }

    private async Task WriteRawAsync(string json, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new InvalidOperationException("Codex app-server no esta iniciado.");
        await _writeGate.WaitAsync(ct);
        try { await stdin.WriteLineAsync(json.AsMemory(), ct); }
        finally { _writeGate.Release(); }
    }

    private void BufferAgentDelta(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        var itemId = ReadString(parameters, "itemId");
        var delta = ReadString(parameters, "delta");
        if (threadId is null || itemId is null || delta is null ||
            !_threadSessions.TryGetValue(threadId, out var internalId) ||
            !_sessions.TryGetValue(internalId, out var state)) return;
        state.GetItem(itemId).Buffer.Append(delta);
        state.Output?.AppendDelta(itemId, "agent", delta);
    }

    private void BufferReasoningDelta(JsonElement parameters, bool summary = false)
    {
        var threadId = ReadString(parameters, "threadId");
        var itemId = ReadString(parameters, "itemId") ?? ReadString(parameters, "id");
        var delta = ReadString(parameters, "delta") ?? ReadString(parameters, "text");
        if (threadId is null || itemId is null || delta is null ||
            !_threadSessions.TryGetValue(threadId, out var internalId) ||
            !_sessions.TryGetValue(internalId, out var state)) return;
        // Separar summary legible de textDelta raw incluso cuando pertenecen al mismo itemId.
        var summaryIndex = parameters.TryGetProperty("summaryIndex", out var indexValue) &&
                           indexValue.ValueKind == JsonValueKind.Number &&
                           indexValue.TryGetInt32(out var index)
            ? Math.Max(0, index) : 0;
        var outputId = summary ? $"{itemId}:summary:{summaryIndex}" : itemId;
        state.GetItem(outputId).Buffer.Append(delta);
        state.Output?.AppendDelta(outputId, summary ? "reasoning-summary" : "reasoning", delta);
    }

    private void BufferCommandOutputDelta(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        var itemId = ReadString(parameters, "itemId");
        var delta = ReadString(parameters, "delta") ?? ReadString(parameters, "output");
        if (threadId is null || itemId is null || delta is null ||
            !_threadSessions.TryGetValue(threadId, out var internalId) ||
            !_sessions.TryGetValue(internalId, out var state)) return;
        state.Output?.AppendDetail(itemId, delta);
    }

    private async Task HandleItemStartedAsync(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        if (threadId is null || !_threadSessions.TryGetValue(threadId, out var internalId) ||
            !_sessions.TryGetValue(internalId, out var state) ||
            !parameters.TryGetProperty("item", out var item)) return;

        var type = ReadString(item, "type");
        if (type is not ("commandExecution" or "mcpToolCall" or "webSearch" or "dynamicToolCall"))
            return;
        var itemId = ReadString(item, "id") ?? Guid.NewGuid().ToString("N");
        var tool = ReadToolItem(type, item);
        if (tool is null) return;
        state.GetItem(itemId).ToolOpened = true;
        if (state.Output is not null)
            await state.Output.PublishTool(itemId, tool.Role, tool.Title, tool.Detail, phase: "part");
    }

    private async Task CompleteItemAsync(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        if (threadId is null || !_threadSessions.TryGetValue(threadId, out var internalId) ||
            !_sessions.TryGetValue(internalId, out var state) ||
            !parameters.TryGetProperty("item", out var item)) return;

        var type = ReadString(item, "type");
        if (string.Equals(type, "fileChange", StringComparison.Ordinal))
        {
            var fileItemId = ReadString(item, "id") ?? Guid.NewGuid().ToString("N");
            var changes = ReadFileChanges(item);
            if (changes.Count > 0)
                await WithBusinessAsync((business, ct) => business.PublishSessionFileChangesAsync(
                    state.InternalSessionId, $"codex:{state.ThreadId}:{fileItemId}", changes, state.Cwd, ct), CancellationToken.None);
            return;
        }

        var itemId = ReadString(item, "id") ?? Guid.NewGuid().ToString("N");
        var itemState = state.GetItem(itemId);
        if (itemState.Published) return;

        if (string.Equals(type, "agentMessage", StringComparison.Ordinal))
        {
            var text = itemState.Buffer.Length > 0 ? itemState.Buffer.ToString() : ReadString(item, "text");
            if (string.IsNullOrWhiteSpace(text)) return;
            itemState.Release();
            if (state.Output is not null)
                await state.Output.Seal(itemId, "agent", canonico: text);
            else
                await PublishOutputAsync(state, itemId, text);
            return;
        }

        if (string.Equals(type, "reasoning", StringComparison.Ordinal))
        {
            // Los resúmenes de Codex son legibles; textDelta es texto de razonamiento crudo.
            var summaries = ReadReasoningSummaryParts(item);
            if (state.Output is not null)
                for (var i = 0; i < summaries.Count; i++)
                {
                    var summaryId = $"{itemId}:summary:{i}";
                    var summary = summaries[i];
                    var streamed = state.GetItem(summaryId).Buffer.ToString();
                    if (!string.IsNullOrWhiteSpace(summary) || !string.IsNullOrWhiteSpace(streamed))
                        await state.Output.Seal(summaryId, "reasoning-summary",
                            canonico: string.IsNullOrWhiteSpace(summary) ? streamed : summary);
                    state.GetItem(summaryId).Release();
                }
            var raw = itemState.Buffer.Length > 0 ? itemState.Buffer.ToString() : ReadString(item, "text");
            itemState.Release();
            if (state.Output is not null && !string.IsNullOrWhiteSpace(raw))
                await state.Output.Seal(itemId, "reasoning", canonico: raw);
            return;
        }

        // Herramientas: sellar con formato ReadToolItem (Role = command/tool/search).
        if (ReadToolItem(type, item) is { } tool)
        {
            itemState.Release();
            if (state.Output is not null)
                await state.Output.PublishTool(itemId, tool.Role, tool.Title, tool.Detail, phase: "final");
        }
    }

    private async Task CompleteTurnAsync(JsonElement parameters)
    {
        var threadId = ReadString(parameters, "threadId");
        if (threadId is null || !parameters.TryGetProperty("turn", out var turn)
            || ReadString(turn, "id") is not { } turnId) return;
        await _admissionGate.WaitAsync();
        try
        {
            if (_activeThreadTurns.TryGetValue(threadId, out var currentTurn) && currentTurn != turnId) return;
            SessionState? state = null;
            if (_threadSessions.TryGetValue(threadId, out var internalId)) _sessions.TryGetValue(internalId, out state);
            if (state?.ActiveTurnId is { } activeTurn && activeTurn != turnId) return;
            _activeThreadTurns.TryRemove(new KeyValuePair<string, string>(threadId, turnId));
            if (state is not null) state.ActiveTurnId = null;
            try
            {
                if (state is not null)
                {
                    var status = ReadString(turn, "status") ?? "failed";
                    var reason = turn.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null
                        ? error.GetRawText() : null;
                    await PublishStatusAsync(state, status switch
                    {
                        "completed" => "Completed",
                        "interrupted" => "Stopped",
                        _ => "Failed"
                    }, reason, CancellationToken.None);
                }
            }
            finally { await ReleaseThreadAsync(threadId, CancellationToken.None); }
        }
        finally { _admissionGate.Release(); }
    }

    // Caller holds admission: a follow-up cannot start between the idle check and unsubscribe.
    private async Task ReleaseIdleThreadsAsync(CancellationToken ct)
    {
        foreach (var threadId in _subscribedThreads.Keys)
            if (!_activeThreadTurns.ContainsKey(threadId)
                && (!_threadSessions.TryGetValue(threadId, out var internalId)
                    || !_sessions.TryGetValue(internalId, out var state) || state.ActiveTurnId is null))
                await ReleaseThreadAsync(threadId, ct);
    }

    private async Task ReleaseThreadAsync(string threadId, CancellationToken ct)
    {
        if (!_subscribedThreads.ContainsKey(threadId) || _stdin is null || _activeThreadTurns.ContainsKey(threadId)) return;
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_closingThreads.TryAdd(threadId, closing)) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var unsubscribed = false;
        try
        {
            var result = await SendRequestAsync("thread/unsubscribe", new { threadId }, timeout.Token);
            var status = ReadString(result, "status");
            if (status is not ("unsubscribed" or "notSubscribed" or "notLoaded"))
                throw new InvalidOperationException("Codex no confirmo thread/unsubscribe.");
            unsubscribed = true;
            _subscribedThreads.TryRemove(threadId, out _);
            if (_threadSessions.TryRemove(threadId, out var internalId)) _sessions.TryRemove(internalId, out _);
            if (status == "notLoaded") CompleteThreadRelease(threadId);
            await closing.Task.WaitAsync(timeout.Token);
            _logger.LogInformation("Codex thread {ThreadId} liberado; MCP y terminales descargados.", threadId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "No se pudo confirmar la liberacion del thread Codex {ThreadId}; se conserva el seguimiento.", threadId);
        }
        finally
        {
            // Si unsubscribe fallo, el heartbeat puede repetir solo esta liberacion, nunca el turno.
            if (!unsubscribed) _closingThreads.TryRemove(new KeyValuePair<string, TaskCompletionSource>(threadId, closing));
        }
    }

    private void CompleteThreadRelease(string threadId)
    {
        if (_closingThreads.TryRemove(threadId, out var closing)) closing.TrySetResult();
    }

    private Task PublishOutputAsync(SessionState state, string itemId, string text)
        => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = state.InternalSessionId,
            ExternalSessionId = state.ThreadId,
            Seq = 0,
            SourceEventId = $"codex:{state.ThreadId}:{itemId}",
            Stream = "agent",
            Chunk = text.TrimEnd(),
            Ts = DateTime.UtcNow
        }, ct), CancellationToken.None);

    private Task PublishStatusAsync(SessionState state, string status, string? reason, CancellationToken ct)
        => PublishStatusEventAsync(new SessionStatusChangedEvent
        {
            InternalSessionId = state.InternalSessionId,
            ExternalSessionId = state.ThreadId,
            Status = status,
            Reason = reason,
            Ts = DateTime.UtcNow
        }, ct);

    private Task PublishStatusEventAsync(SessionStatusChangedEvent status, CancellationToken ct)
        => StatusPublisher is { } publish ? publish(status, ct)
            : WithBusinessAsync((business, token) => business.OnSessionStatusChangedAsync(status, token), ct);

    private Task PublishCompactionAsync(CompactSessionCommand command, string status, string? reason,
        CancellationToken ct)
        => WithBusinessAsync((business, token) => business.PublishSessionCompactionAsync(new SessionCompactionEvent
        {
            InternalSessionId = command.InternalSessionId, OperationId = command.OperationId,
            Status = status, Reason = reason, Ts = DateTime.UtcNow
        }, token), ct);

    private async Task FailActiveSessionsAsync(string reason)
    {
        foreach (var state in _sessions.Values)
            _questions?.AbandonSession(state.InternalSessionId, reason);
        foreach (var state in _sessions.Values.Where(value => value.ActiveTurnId is not null))
        {
            try { await PublishStatusAsync(state, "Failed", reason, CancellationToken.None); }
            catch (Exception ex) { _logger.LogError(ex, "No se pudo marcar la sesión Codex como fallida."); }
            state.ActiveTurnId = null;
        }
    }

    private async Task WithBusinessAsync(Func<AgentSessionBusiness, CancellationToken, Task> action,
        CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AgentSessionBusiness>(), ct);
    }

    private async Task ReadStderrAsync(Process process)
    {
        while (!_disposing && await process.StandardError.ReadLineAsync() is { } line)
            if (!string.IsNullOrWhiteSpace(line)) _logger.LogDebug("codex app-server: {Line}", line);
    }

    private async Task<string?> ResolveExeAsync(CancellationToken ct)
    {
        if (_resolvedExe is not null && File.Exists(_resolvedExe)) return _resolvedExe;
        if (!string.IsNullOrWhiteSpace(_options.CodexExePath))
        {
            var configured = Path.GetFullPath(_options.CodexExePath);
            if (File.Exists(configured)) return _resolvedExe = configured;
            return null;
        }

        if (!OperatingSystem.IsWindows())
            return _resolvedExe = AgentCliLauncher.ResolveExe(_options.CodexExePath, ["codex"],
                AgentCliLauncher.MacCodexPaths("/Applications").Concat(AgentCliLauncher.MacCodexPaths(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Applications"))).ToArray());

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
            if (File.Exists(candidate)) return _resolvedExe = candidate;
        }

        if (OperatingSystem.IsWindows() &&
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } localAppData)
        {
            if (FindInstalledExe(localAppData) is { } installedApp) return _resolvedExe = installedApp;
        }

        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();
        return null;
    }

    internal static string? FindInstalledExe(string localAppData)
    {
        var legacy = Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe");
        if (File.Exists(legacy)) return legacy;
        var bin = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        var flat = Path.Combine(bin, "codex.exe");
        if (File.Exists(flat)) return flat;
        if (!Directory.Exists(bin)) return null;
        // El cliente de escritorio publica el CLI en directorios de version con hash.
        // Las tareas de Windows no heredan el PATH que el cliente prepara para sus herramientas.
        return Directory.EnumerateDirectories(bin)
            .Select(directory => Path.Combine(directory, "codex.exe"))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static string ReadRequiredString(JsonElement element, string objectName, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(objectName, out var nested) &&
            ReadString(nested, propertyName) is { Length: > 0 } value) return value;
        throw new InvalidOperationException($"Respuesta codex app-server sin {objectName}.{propertyName}.");
    }

    private static string? ReadString(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string ReadThreadStatus(JsonElement thread)
        => thread.TryGetProperty("status", out var status)
            ? ReadString(status, "type") ?? "notLoaded"
            : "notLoaded";

    private static string? FindActiveTurnId(JsonElement thread)
    {
        if (!thread.TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var turn in turns.EnumerateArray().Reverse())
        {
            var status = ReadString(turn, "status");
            if (status is "inProgress" or "in_progress")
                return ReadString(turn, "id");
        }
        return null;
    }

    // ---- Items de herramienta (doc app-server: ThreadItem union) ----

    private sealed record CodexToolItem(string Role, string Title, string? Detail);

    private static readonly JsonSerializerOptions PrettyJsonOptions = new() { WriteIndented = true };

    private static CodexToolItem? ReadToolItem(string? type, JsonElement item) => type switch
    {
        "commandExecution" => ReadCommandExecution(item),
        "mcpToolCall" => ReadMcpToolCall(item),
        "webSearch" => ReadWebSearch(item),
        "fileChange" => ReadFileChange(item),
        _ => null
    };

    private static CodexToolItem ReadCommandExecution(JsonElement item)
    {
        // `command` es string en v2; versiones antiguas persisten un array de argumentos.
        var command = ReadString(item, "command");
        if (command is null && item.TryGetProperty("command", out var parts) && parts.ValueKind == JsonValueKind.Array)
            command = string.Join(" ", parts.EnumerateArray()
                .Where(part => part.ValueKind == JsonValueKind.String)
                .Select(part => part.GetString()));

        var detail = new StringBuilder();
        var output = ReadString(item, "aggregatedOutput");
        if (!string.IsNullOrWhiteSpace(output)) detail.Append(output.TrimEnd());
        if (item.TryGetProperty("exitCode", out var exit) && exit.ValueKind == JsonValueKind.Number &&
            exit.TryGetInt32(out var exitCode) && exitCode != 0)
        {
            if (detail.Length > 0) detail.AppendLine();
            detail.Append($"exit {exitCode}");
        }
        var status = ReadString(item, "status");
        if (status is "failed" or "declined")
        {
            if (detail.Length > 0) detail.AppendLine();
            detail.Append($"estado: {status}");
        }
        return new CodexToolItem("command", SingleLine(command ?? "comando"), CapDetail(detail.ToString()));
    }

    private static CodexToolItem ReadMcpToolCall(JsonElement item)
    {
        var server = ReadString(item, "server");
        var tool = ReadString(item, "tool") ?? "tool";
        var title = string.IsNullOrWhiteSpace(server) ? tool : $"{server} · {tool}";
        string? detail = null;
        if (item.TryGetProperty("error", out var error) &&
            error.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            detail = error.ValueKind == JsonValueKind.String ? error.GetString() : PrettyJson(error);
        else if (item.TryGetProperty("result", out var result) &&
            result.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            detail = PrettyJson(result);
        return new CodexToolItem("tool", SingleLine(title), CapDetail(detail));
    }

    private static CodexToolItem ReadWebSearch(JsonElement item)
    {
        var query = ReadString(item, "query");
        if (query is null && item.TryGetProperty("action", out var action) && action.ValueKind == JsonValueKind.Object)
            query = ReadString(action, "query") ?? ReadString(action, "url") ?? ReadString(action, "pattern");
        return new CodexToolItem("search",
            string.IsNullOrWhiteSpace(query) ? "Búsqueda web" : $"Búsqueda: {SingleLine(query)}", null);
    }

    private static CodexToolItem ReadFileChange(JsonElement item)
    {
        var names = new List<string>();
        var detail = new StringBuilder();
        if (item.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
        {
            foreach (var change in changes.EnumerateArray())
            {
                var path = ReadString(change, "path") ?? "";
                var kind = ReadString(change, "kind") ?? "";
                if (path.Length > 0) names.Add(Path.GetFileName(path));
                if (detail.Length > 0) detail.AppendLine();
                detail.AppendLine($"── {path}{(kind.Length > 0 ? $" ({kind})" : "")}");
                var diff = ReadString(change, "diff");
                if (!string.IsNullOrWhiteSpace(diff)) detail.Append(diff.TrimEnd());
            }
        }
        var title = names.Count == 0
            ? "Cambios de archivos"
            : $"Editado: {string.Join(", ", names.Take(3))}{(names.Count > 3 ? $" +{names.Count - 3}" : "")}";
        return new CodexToolItem("files", SingleLine(title), CapDetail(detail.ToString()));
    }

    public static List<SessionFileChangePayload> ReadFileChanges(JsonElement item)
    {
        var result = new List<SessionFileChangePayload>();
        if (!item.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array) return result;
        foreach (var change in changes.EnumerateArray())
        {
            var path = ReadString(change, "path");
            if (string.IsNullOrWhiteSpace(path)) continue;
            result.Add(SessionFileChangeNormalizer.Normalize(path, ReadString(change, "kind"), ReadString(change, "diff")));
        }
        return result;
    }

    private static string PrettyJson(JsonElement element)
        => JsonSerializer.Serialize(element, PrettyJsonOptions);

    private static string SingleLine(string value)
    {
        var line = value.Replace("\r", " ").Replace("\n", " ").Trim();
        return line.Length <= 200 ? line : line[..200] + "…";
    }

    private static string? CapDetail(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        return value.Length <= 20000 ? value : value[..20000] + $"{Environment.NewLine}… (truncado)";
    }

    private static string ReadUserMessage(JsonElement item)
    {
        if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return "";
        return string.Join("\n", content.EnumerateArray()
            .Where(part => ReadString(part, "type") is "text" or "inputText")
            .Select(part => ReadString(part, "text"))
            .Where(text => !string.IsNullOrWhiteSpace(text)));
    }

    private static DateTime ReadUnixDate(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
            : DateTime.UnixEpoch;

    private void StopProcess()
    {
        _quotaScope = Guid.NewGuid().ToString("N");
        _usageObservedSessions.Clear();
        _latestLimits = null;
        foreach (var threadId in _closingThreads.Keys) CompleteThreadRelease(threadId);
        _subscribedThreads.Clear();
        var process = _process;
        _stdin = null;
        _process = null;
        if (process is null) return;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        process.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _disposing = true;
        StopProcess();
        var tasks = new[] { _readerTask, _stderrTask }.Where(task => task is not null).Cast<Task>();
        try { await Task.WhenAll(tasks); } catch { }
        await _notifications.DisposeAsync();
        _lifecycleGate.Dispose();
        _writeGate.Dispose();
        _admissionGate.Dispose();
    }

    private sealed class SessionState(string internalSessionId, string threadId, string? cwd = null)
    {
        private readonly ConcurrentDictionary<string, ItemState> _items = new(StringComparer.Ordinal);
        public string InternalSessionId { get; } = internalSessionId;
        public string ThreadId { get; } = threadId;
        public string? Cwd { get; } = cwd;
        public string? ActiveTurnId { get; set; }
        public SessionOutputWriter? Output { get; set; }
        public ItemState GetItem(string itemId) => _items.GetOrAdd(itemId, _ => new ItemState());
    }

    private sealed class ItemState
    {
        public StringBuilder Buffer { get; private set; } = new();
        public bool Published { get; set; }
        public bool ToolOpened { get; set; }
        public void Release() { Published = true; Buffer = new(); }
    }
}
