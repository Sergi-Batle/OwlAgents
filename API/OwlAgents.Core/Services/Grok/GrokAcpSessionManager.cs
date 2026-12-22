using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Lookup;

namespace OwlAgents.Core.Services.Grok;

// El contrato vive en IAgentProvider; esta interfaz solo da un tipo con nombre para el DI y los tests.
public interface IGrokAcpSessionManager : IAgentProvider
{
}

// Integracion directa con Grok Build CLI en modo ACP: un proceso
// `grok agent --always-approve [--model] [--effort] stdio` por sesion activa, JSON-RPC por stdio
// (Agent Client Protocol, protocolVersion 1). Handshake initialize -> authenticate -> session/new;
// el sessionId ACP se persiste en AgentSession.ExternalSessionId y permite resucitar la sesion con
// `session/load` (agentCapabilities.loadSession=true) tras idle-kill o reinicio de la API.
// Verificado con grok 0.2.112.
//
// Diferencia con claude/pi: ACP no emite "mensaje cerrado", solo `session/update` con
// `agent_message_chunk`. Un mensaje = tramo maximo de chunks de texto consecutivos: cualquier otro
// update (tool_call, agent_thought_chunk...) o el fin de turno lo cierra y lo publica.
public sealed class GrokAcpSessionManager : IGrokAcpSessionManager, IAgentNativeSessionBrowser, IAsyncDisposable
{
    private static readonly object NativeIndexCacheGate = new();
    private static NativeIndexCacheEntry? NativeIndexCache;
    private readonly IServiceScopeFactory _scopes;
    private readonly BaseTypes.Options.AgentRuntimeOptions _options;
    private readonly ILogger<GrokAcpSessionManager> _logger;
    private readonly ConcurrentDictionary<string, GrokSession> _sessions = new(StringComparer.Ordinal);
    private string? _resolvedExe;
    private volatile bool _disposing;

    public GrokAcpSessionManager(IServiceScopeFactory scopes,
        IOptions<BaseTypes.Options.AgentRuntimeOptions> options,
        ILogger<GrokAcpSessionManager> logger)
    {
        _scopes = scopes;
        _options = options.Value;
        _logger = logger;
    }

    public string Key => "grok";

    public IReadOnlyList<string> Aliases { get; } = [];

    public AgentProviderCapabilities Capabilities { get; } = new()
    {
        SupportsResume = true,              // session/load (agentCapabilities.loadSession)
        SupportsSteering = false,           // la respuesta del turno solo llega con stopReason
        SupportsFileChanges = true,
        SupportsUsageReporting = true,      // ACP usage_update cuando runtime lo emite
        SupportsImages = true,
        SupportsFollowUp = true,
        SupportsManualCompaction = false,
        SupportsSessionListing = true,      // session_search.sqlite + fallback JSONL
        SupportsReconcile = true,
        SupportsIdleSweep = true,
        ThinkingLevels = ["off", "minimal", "low", "medium", "high", "xhigh", "max", "ultra", "ultracode"],
        ThinkingNote = "grok --effort solo admite low|medium|high: los niveles altos colapsan a high y los bajos a low."
    };

    public static bool IsGrokProvider(string? provider)
        => string.Equals(provider?.Trim(), "grok", StringComparison.OrdinalIgnoreCase);

    // `grok --effort` (0.2.112) solo expone low/medium/high (reasoningEfforts de grok-4.5).
    // Los niveles altos de otros providers colapsan a high y los bajos a low; desconocido => null
    // (se omite el flag y decide la CLI, que usa high por defecto).
    public static string? MapEffort(string? thinking) => thinking?.Trim().ToLowerInvariant() switch
    {
        "off" or "minimal" or "low" => "low",
        "medium" => "medium",
        "high" or "xhigh" or "max" or "ultra" or "ultracode" => "high",
        _ => null
    };

    // `--no-auto-update` evita el chequeo de actualizacion en background (recomendado por la doc para
    // ACP/headless). model/effort/always-approve son opciones de `grok agent`, ANTES del subcomando.
    public static IReadOnlyList<string> BuildArguments(string? model, string? effort)
    {
        var args = new List<string> { "--no-auto-update", "agent", "--always-approve" };
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model.Trim()]);
        if (!string.IsNullOrWhiteSpace(effort)) args.AddRange(["--effort", effort.Trim()]);
        args.Add("stdio");
        return args;
    }

    // Metodo de autenticacion ACP: la API key gana si esta en el entorno del host y el agente la
    // ofrece; si no, el token cacheado por `grok login`. Sin ninguno de los dos no hay sesion posible
    // (el agente solo ofrece 'grok.com', que abre un flujo interactivo).
    public static string? SelectAuthMethod(IEnumerable<string> authMethods, bool hasApiKey)
    {
        var offered = new HashSet<string>(authMethods, StringComparer.Ordinal);
        if (hasApiKey && offered.Contains("xai.api_key")) return "xai.api_key";
        return offered.Contains("cached_token") ? "cached_token" : null;
    }

    public static string BuildRequestJson(long id, string method, object? parameters)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });

    public static string BuildNotificationJson(string method, object? parameters)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params = parameters });

    public static string BuildResultJson(long id, object result)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result });

    public static string BuildErrorJson(long id, int code, string message)
        => JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } });

    // Capacidades de cliente que declara OwlCore: el agente hace su propio IO de ficheros y
    // terminal, asi que no se exponen los metodos fs/* ni terminal/* del protocolo.
    public static object BuildInitializeParams() => new
    {
        protocolVersion = 1,
        clientCapabilities = new
        {
            fs = new { readTextFile = false, writeTextFile = false },
            terminal = false
        }
    };

    // Discrimina una linea JSON-RPC. Linea no-JSON o forma desconocida => null.
    public static GrokRpcMessage? ParseRpcMessage(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var id = root.TryGetProperty("id", out var idValue) && idValue.ValueKind == JsonValueKind.Number &&
                     idValue.TryGetInt64(out var parsedId) ? parsedId : (long?)null;
            var method = ReadString(root, "method");

            if (method is not null)
                return new GrokRpcMessage(id is null ? GrokRpcKind.Notification : GrokRpcKind.Request, id, method,
                    root.TryGetProperty("params", out var parameters) ? parameters.Clone() : default);

            if (id is null) return null;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                return new GrokRpcMessage(GrokRpcKind.Error, id, null, default,
                    ReadString(error, "message") ?? "error jsonrpc sin mensaje");
            return new GrokRpcMessage(GrokRpcKind.Result, id, null,
                root.TryGetProperty("result", out var result) ? result.Clone() : default);
        }
        catch (JsonException) { return null; }
    }

    // Contenido de un `session/update`. agent_message_chunk / agent_thought_chunk / tool_call.
    // agent_thought_chunk NO cierra el mensaje de agente (stream reasoning propio).
    public static GrokUpdate ParseSessionUpdate(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
            return new GrokUpdate(GrokUpdateKind.Other);

        var updateType = ReadString(update, "sessionUpdate");
        if (updateType is "tool_call" or "tool_call_update")
        {
            var status = ReadString(update, "status") ?? ReadString(update, "state");
            var toolCallId = ReadString(update, "toolCallId") ?? ReadString(update, "id");
            // ACP: `kind` es la categoria (execute/read/edit/search/fetch/think/other) y `title` el
            // texto que enseña el cliente. La categoria decide el verbo del desplegable.
            var toolKind = ReadString(update, "kind");
            var title = ReadString(update, "title") ?? toolKind ?? ReadString(update, "name");
            var rawDetail = update.TryGetProperty("rawInput", out var rawIn) ? rawIn.GetRawText()
                : update.TryGetProperty("content", out var toolContent) ? toolContent.GetRawText() : null;
            var files = ExtractFileDiffs(update);
            return new GrokUpdate(GrokUpdateKind.ToolCall, ToolCallId: toolCallId,
                Completed: status is "completed" or "complete" or "success" or "failed" or "error",
                Changes: files, Title: title, Detail: rawDetail,
                Failed: status is "failed" or "error", ToolKind: toolKind);
        }
        if (string.Equals(updateType, "agent_thought_chunk", StringComparison.Ordinal))
        {
            var thought = ExtractChunkText(update);
            return string.IsNullOrEmpty(thought)
                ? new GrokUpdate(GrokUpdateKind.Other)
                : new GrokUpdate(GrokUpdateKind.AgentThoughtChunk, thought);
        }
        if (!string.Equals(updateType, "agent_message_chunk", StringComparison.Ordinal))
            return new GrokUpdate(GrokUpdateKind.Other);

        var text = ExtractChunkText(update);
        return string.IsNullOrEmpty(text)
            ? new GrokUpdate(GrokUpdateKind.Other)
            : new GrokUpdate(GrokUpdateKind.AgentMessageChunk, text);
    }

    private static string? ExtractChunkText(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Object ||
            !string.Equals(ReadString(content, "type"), "text", StringComparison.Ordinal))
            return null;
        return ReadString(content, "text");
    }

    private static List<SessionFileChangePayload> ExtractFileDiffs(JsonElement value)
    {
        var changes = new List<SessionFileChangePayload>();
        Visit(value);
        return changes;
        void Visit(JsonElement node)
        {
            if (node.ValueKind == JsonValueKind.Array) { foreach (var child in node.EnumerateArray()) Visit(child); return; }
            if (node.ValueKind != JsonValueKind.Object) return;
            var path = ReadString(node, "path");
            var oldText = ReadString(node, "oldText"); var newText = ReadString(node, "newText");
            if (!string.IsNullOrWhiteSpace(path) && (oldText is not null || newText is not null))
            {
                var kind = oldText is null ? "add" : newText is null ? "delete" : "update";
                changes.Add(SessionFileChangeNormalizer.Normalize(path, kind,
                    SessionFileChangeNormalizer.CreateUnifiedDiff(path, oldText, newText, kind)));
                return;
            }
            foreach (var property in node.EnumerateObject()) Visit(property.Value);
        }
    }

    // Opcion elegida ante un `session/request_permission`: allow_always manda; si no, allow_once.
    // Sin ninguna permitida => null (se rechaza el turno). Con --always-approve no deberia llegar.
    public static string? SelectPermissionOption(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("options", out var options) || options.ValueKind != JsonValueKind.Array)
            return null;

        var candidates = options.EnumerateArray()
            .Where(option => option.ValueKind == JsonValueKind.Object)
            .Select(option => (Id: ReadString(option, "optionId"), Kind: ReadString(option, "kind")))
            .Where(option => !string.IsNullOrWhiteSpace(option.Id))
            .ToList();

        return candidates.FirstOrDefault(o => o.Kind == "allow_always").Id
               ?? candidates.FirstOrDefault(o => o.Kind == "allow_once").Id;
    }

    public Task<bool> IsAvailableAsync(CancellationToken ct = default)
        => Task.FromResult(ResolveExe() is not null);

    public Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit,
        CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok", "sessions");
        var boundedLimit = Math.Clamp(limit, 1, 100);
        var indexed = ListNativeIndex(root, boundedLimit);
        var files = ListNativeSummaries(root, boundedLimit);
        IReadOnlyList<NativeAgentSessionData> result = indexed.Concat(files)
            .GroupBy(x => x.ExternalSessionId, StringComparer.Ordinal)
            .Select(MergeNativeVariants)
            .OrderByDescending(x => x.UpdatedAt)
            .Take(boundedLimit)
            .ToArray();
        return Task.FromResult(result);
    }

    /// <summary>
    /// Misma sesion vista por el indice sqlite y por disco: gana la mas reciente, pero el Cwd, el
    /// titulo y el preview se completan con la primera variante que los traiga. Sin esto una fila de
    /// disco sin Cwd tapaba la del indice y la sesion ya no se podia importar (import exige Repo).
    /// </summary>
    public static NativeAgentSessionData MergeNativeVariants(IEnumerable<NativeAgentSessionData> group)
    {
        var ordered = group.OrderByDescending(x => x.UpdatedAt).ToList();
        var best = ordered[0];
        return new NativeAgentSessionData
        {
            Provider = best.Provider,
            ExternalSessionId = best.ExternalSessionId,
            Title = ordered.Select(x => x.Title).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
            Preview = ordered.Select(x => x.Preview).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "",
            Cwd = ordered.Select(x => x.Cwd).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "",
            CreatedAt = best.CreatedAt,
            UpdatedAt = best.UpdatedAt,
            Status = best.Status,
            Imported = best.Imported
        };
    }

    /// <summary>
    /// Escaneo de disco de grok: <c>&lt;root&gt;/&lt;cwd-codificado&gt;/&lt;session-id&gt;/summary.json</c>.
    /// El id y el cwd salen de ese summary, no del transcript. Recorrer <c>*.jsonl</c> a ciegas
    /// inventaba sesiones inexistentes a partir del nombre del fichero (<c>chat_history</c>,
    /// <c>rewind_points</c>, <c>prompt_history</c>) y ademas las dejaba sin Cwd.
    /// </summary>
    public static IReadOnlyList<NativeAgentSessionData> ListNativeSummaries(string root, int limit)
    {
        if (!Directory.Exists(root)) return [];
        var boundedLimit = Math.Clamp(limit, 1, 100);
        var sessions = new List<NativeAgentSessionData>();
        try
        {
            var files = Directory.EnumerateFiles(root, "summary.json", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Take(Math.Clamp(boundedLimit * 4, 20, 400));
            foreach (var info in files)
            {
                try
                {
                    if (ReadNativeSummary(info) is { } data) sessions.Add(data);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return sessions
            .Where(value => !string.IsNullOrWhiteSpace(value.ExternalSessionId))
            .GroupBy(value => value.ExternalSessionId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(value => value.UpdatedAt).First())
            .OrderByDescending(value => value.UpdatedAt)
            .Take(boundedLimit)
            .ToList();
    }

    private static NativeAgentSessionData? ReadNativeSummary(FileInfo info)
    {
        var sessionDirectory = info.Directory;
        if (sessionDirectory is null) return null;

        using var document = JsonDocument.Parse(File.ReadAllText(info.FullName));
        var root = document.RootElement;
        var infoNode = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("info", out var value)
            ? value
            : default;

        var id = (ReadString(infoNode, "id") ?? sessionDirectory.Name).Trim();
        if (id.Length == 0) return null;
        var cwd = (ReadString(infoNode, "cwd") ?? DecodeCwdDirectory(sessionDirectory.Parent?.Name)).Trim();
        var summary = ReadString(root, "session_summary")?.Trim();
        var updatedAt = ParseSummaryTimestamp(ReadString(root, "updated_at")) ?? info.LastWriteTimeUtc;

        return new NativeAgentSessionData
        {
            Provider = "grok",
            ExternalSessionId = id,
            Title = string.IsNullOrWhiteSpace(summary) ? null : Truncate(summary),
            Preview = ReadSummaryPreview(sessionDirectory),
            Cwd = cwd,
            CreatedAt = ParseSummaryTimestamp(ReadString(root, "created_at")) ?? info.CreationTimeUtc,
            UpdatedAt = updatedAt,
            Status = "idle"
        };
    }

    /// <summary>Primer mensaje de usuario del transcript: es lo que el rail pinta si no hay titulo.</summary>
    private static string ReadSummaryPreview(DirectoryInfo sessionDirectory)
    {
        var transcript = Path.Combine(sessionDirectory.FullName, "chat_history.jsonl");
        if (!File.Exists(transcript)) return "";
        try
        {
            var seen = 0;
            foreach (var line in File.ReadLines(transcript))
            {
                if (++seen > 200) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                using var document = JsonDocument.Parse(line);
                if (!string.Equals(ReadString(document.RootElement, "type"), "user", StringComparison.Ordinal))
                    continue;
                var text = ExtractUserPrompt(NativeSessionFiles.FindFirstText(document.RootElement));
                if (text.Length > 0) return Truncate(text);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
        return "";
    }

    /// <summary>
    /// El primer turno de grok viaja envuelto en contexto inyectado (<c>&lt;user_info&gt;</c>,
    /// <c>&lt;git_status&gt;</c>, <c>&lt;system-reminder&gt;</c>...). El prompt real es el
    /// <c>&lt;user_query&gt;</c>; sin el, el preview del rail seria la cabecera del entorno.
    /// </summary>
    public static string ExtractUserPrompt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var query = System.Text.RegularExpressions.Regex.Match(text,
            "<user_query>([\\s\\S]*?)</user_query>",
            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        if (query.Success) return query.Groups[1].Value.Trim();
        return System.Text.RegularExpressions.Regex.Replace(text,
            "<([a-zA-Z0-9_-]+)>[\\s\\S]*?</\\1>", "",
            System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
    }

    /// <summary>
    /// Grok nombra la carpeta de cada cwd con la ruta escapada (<c>C%3A%5Cwork%5COwl</c>).
    /// Es el unico sitio donde aparece cuando el summary no trae <c>info.cwd</c>.
    /// </summary>
    public static string DecodeCwdDirectory(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        try
        {
            var decoded = Uri.UnescapeDataString(name).Trim();
            return decoded.Contains('\\') || decoded.Contains('/') ? decoded : "";
        }
        catch (UriFormatException) { return ""; }
    }

    private static DateTime? ParseSummaryTimestamp(string? value)
        => DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private IReadOnlyList<NativeAgentSessionData> ListNativeIndex(string root, int limit)
    {
        var path = Path.Combine(root, "session_search.sqlite");
        if (!File.Exists(path)) return [];
        try
        {
            var mtime = File.GetLastWriteTimeUtc(path);
            lock (NativeIndexCacheGate)
                if (NativeIndexCache is { } cached && cached.Path == path && cached.Mtime == mtime &&
                    cached.ExpiresAt > DateTime.UtcNow && cached.Limit >= limit)
                    return cached.Sessions.Take(limit).ToArray();

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
                Pooling = false,
                DefaultTimeout = 1
            };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                SELECT session_id, cwd, updated_at, title, content
                FROM session_docs
                ORDER BY updated_at DESC
                LIMIT $limit
                """;
            command.Parameters.AddWithValue("$limit", limit);
            using var reader = command.ExecuteReader();
            var sessions = new List<NativeAgentSessionData>(limit);
            while (reader.Read())
            {
                var updatedAt = DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(2)).UtcDateTime;
                sessions.Add(new NativeAgentSessionData
                {
                    Provider = Key,
                    ExternalSessionId = reader.GetString(0),
                    Cwd = reader.GetString(1),
                    UpdatedAt = updatedAt,
                    CreatedAt = updatedAt,
                    Title = reader.GetString(3),
                    Preview = Truncate(reader.GetString(4)),
                    Status = "idle"
                });
            }
            var result = sessions.ToArray();
            lock (NativeIndexCacheGate)
                NativeIndexCache = new NativeIndexCacheEntry(path, mtime, DateTime.UtcNow.AddSeconds(30), limit, result);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or ArgumentOutOfRangeException)
        {
            _logger.LogDebug(ex, "No se pudo leer el indice nativo de sesiones Grok {Path}.", path);
            return [];
        }
    }

    public Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default) => Task.CompletedTask;

    public Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(
        string externalSessionId, CancellationToken ct = default)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok", "sessions");
        // El transcript de grok se llama igual en todas las sesiones (chat_history.jsonl) y no
        // declara su id dentro: emparejar por nombre devolvia siempre vacio y la sesion importada
        // se abria sin mensajes. La carpeta que lo contiene SI es el id.
        var transcripts = FindTranscriptFiles(root, externalSessionId);
        return Task.FromResult(transcripts.Count > 0
            ? NativeSessionFiles.ReadTranscriptFiles(transcripts)
            : NativeSessionFiles.ReadTranscript(root, externalSessionId));
    }

    public static IReadOnlyList<string> FindTranscriptFiles(string root, string externalSessionId)
    {
        if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(externalSessionId)) return [];
        try
        {
            return Directory.EnumerateFiles(root, "chat_history.jsonl", SearchOption.AllDirectories)
                .Where(file => string.Equals(Path.GetFileName(Path.GetDirectoryName(file)), externalSessionId,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(File.GetLastWriteTimeUtc)
                .Take(8)
                .ToList();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    public async Task StartSessionAsync(StartSessionCommand command, CancellationToken ct = default)
    {
        var cwd = ResolveWorkingDirectory(command.Worktree, command.Repo);
        var session = new GrokSession(command.InternalSessionId) { Cwd = cwd };
        if (!_sessions.TryAdd(command.InternalSessionId, session))
            throw new InvalidOperationException($"Sesion grok ya activa: {command.InternalSessionId}.");

        await session.Gate.WaitAsync(ct);
        try
        {
            SpawnLocked(session, cwd, BuildArguments(command.Model, MapEffort(command.Thinking)));
            await HandshakeLockedAsync(session, ct);

            var result = await RequestLockedAsync(session, "session/new",
                new { cwd, mcpServers = Array.Empty<object>() }, ct);
            session.GrokSessionId = ReadString(result, "sessionId")
                ?? throw new InvalidOperationException("grok no devolvio sessionId en session/new.");
            session.Output = CreateOutputWriter(session);

            await WithBusinessAsync((business, token) => business.OnSessionStartedAsync(new SessionStartedEvent
            {
                CorrelationId = command.CorrelationId,
                InternalSessionId = command.InternalSessionId,
                ExternalSessionId = session.GrokSessionId,
                Provider = "grok",
                StartedAt = DateTime.UtcNow
            }, token), ct);

            await BeginTurnLockedAsync(session, command.Input, command.Prompt, ct);
        }
        catch
        {
            _sessions.TryRemove(command.InternalSessionId, out _);
            session.KillProcess();
            throw;
        }
        finally { session.Gate.Release(); }
        await PublishStatusAsync(session, "Running", null, ct);
    }

    public async Task SendMessageAsync(SendMessageCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        var session = _sessions.GetOrAdd(command.InternalSessionId, id =>
        {
            var s = new GrokSession(id) { GrokSessionId = sessionData.ExternalSessionId };
            s.Output = CreateOutputWriter(s);
            return s;
        });
        session.Output ??= CreateOutputWriter(session);
        await session.Gate.WaitAsync(ct);
        try
        {
            if (!session.IsProcessAlive())
            {
                // Idle-kill o API reiniciada: respawn + session/load sobre el sessionId persistido.
                if (string.IsNullOrWhiteSpace(sessionData.ExternalSessionId))
                    throw new InvalidOperationException("La sesion no tiene sessionId de grok asociado todavia.");
                session.GrokSessionId = sessionData.ExternalSessionId;
                session.Output?.SetExternalSessionId(sessionData.ExternalSessionId);
                var cwd = ResolveWorkingDirectory(sessionData.Worktree, sessionData.Repo);
                session.Cwd = cwd;
                var model = await ResolveModelAsync(sessionData.LlmTypeID, ct);
                SpawnLocked(session, cwd, BuildArguments(model, MapEffort(sessionData.Thinking)));
                await HandshakeLockedAsync(session, ct);

                // session/load reemite TODO el historial como session/update antes de responder: se
                // silencia la publicacion mientras dura, esas lineas ya estan en owl.AgentSessionOutput.
                session.Replaying = true;
                try
                {
                    await RequestLockedAsync(session, "session/load", new
                    {
                        sessionId = session.GrokSessionId,
                        cwd,
                        mcpServers = Array.Empty<object>()
                    }, ct);
                }
                finally { session.Replaying = false; }
            }

            await BeginTurnLockedAsync(session, command.Input, command.Message, ct);
        }
        finally { session.Gate.Release(); }
        await PublishStatusAsync(session, "Running", null, ct);
    }

    public Task CompactSessionAsync(CompactSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
        => throw new NotSupportedException("Grok ACP no expone compactación manual.");

    public async Task StopSessionAsync(StopSessionCommand command,
        BaseTypes.Entities.Agents.AgentSessionData sessionData, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(command.InternalSessionId, out var session) && session.IsProcessAlive())
        {
            session.PendingStop = true;
            if (session.TurnActive)
            {
                // session/cancel es cooperativo: el agente responde el session/prompt en curso con
                // stopReason=cancelled. Si no llega en 5 s se mata el proceso; la sesion sigue siendo
                // resumible por session/load gracias a ExternalSessionId en DB.
                try
                {
                    await session.Gate.WaitAsync(ct);
                    try
                    {
                        await session.WriteLineAsync(
                            BuildNotificationJson("session/cancel", new { sessionId = session.GrokSessionId }), ct);
                    }
                    finally { session.Gate.Release(); }
                    await Task.WhenAny(session.TurnDone.Task, Task.Delay(TimeSpan.FromSeconds(5), ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Cancel grok fallo sesion={Session}; se mata el proceso.",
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
            ExternalSessionId = s.GrokSessionId ?? "",
            Status = s.TurnActive ? "running" : "idle"
        }).ToList();

    // Mata procesos sin turno activo; siguiente send respawnea con session/load.
    public Task SweepIdleAsync(TimeSpan idleAfter, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow - idleAfter;
        foreach (var session in _sessions.Values)
            if (!session.TurnActive && session.LastActivityUtc < cutoff)
            {
                _logger.LogInformation("Sesion grok {Session} idle desde {Since:o}; proceso liberado.",
                    session.InternalSessionId, session.LastActivityUtc);
                RemoveAndKill(session.InternalSessionId);
            }
        return Task.CompletedTask;
    }

    // ============================ proceso / handshake ============================

    private void SpawnLocked(GrokSession session, string cwd, IReadOnlyList<string> args)
    {
        var exe = ResolveExe()
            ?? throw new FileNotFoundException("grok no esta disponible en PATH ni en Agents:GrokExePath.");
        var process = Process.Start(AgentCliLauncher.CreatePsi(exe, args, cwd))
            ?? throw new InvalidOperationException("No se pudo iniciar grok.");
        session.Attach(process);
        session.ReaderTask = ReadLoopAsync(session, process);
        session.StderrTask = ReadStderrAsync(session, process);
        _logger.LogInformation("grok iniciado pid={Pid} sesion={Session}.", process.Id, session.InternalSessionId);
    }

    private async Task HandshakeLockedAsync(GrokSession session, CancellationToken ct)
    {
        var init = await RequestLockedAsync(session, "initialize", BuildInitializeParams(), ct);

        var authMethods = init.ValueKind == JsonValueKind.Object &&
                          init.TryGetProperty("authMethods", out var methods) &&
                          methods.ValueKind == JsonValueKind.Array
            ? methods.EnumerateArray().Select(method => ReadString(method, "id")).OfType<string>().ToList()
            : [];

        var hasApiKey = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("XAI_API_KEY"));
        var methodId = SelectAuthMethod(authMethods, hasApiKey)
            ?? throw new InvalidOperationException(
                "grok no esta autenticado en el host de la API: ejecuta `grok login` con ese usuario " +
                "o define la variable de entorno XAI_API_KEY.");

        await RequestLockedAsync(session, "authenticate",
            new { methodId, _meta = new { headless = true } }, ct);
    }

    // Escribe el prompt y deja el turno en marcha: la respuesta de session/prompt solo llega al
    // terminar el turno, asi que se observa fuera del gate.
    private async Task BeginTurnLockedAsync(GrokSession session, IReadOnlyList<AgentInputItemData>? input,
        string? fallbackText, CancellationToken ct)
    {
        session.BeginTurn(Guid.NewGuid().ToString("N"));
        var completion = await DispatchRequestLockedAsync(session, "session/prompt", new
        {
            sessionId = session.GrokSessionId,
            prompt = AgentRichInput.Grok(input, fallbackText)
        }, ct);
        _ = ObserveTurnAsync(session, completion);
    }

    private async Task ObserveTurnAsync(GrokSession session, Task<JsonElement> completion)
    {
        string? failure = null;
        try { await completion; }
        catch (Exception ex) { failure = Truncate(ex.Message); }

        await FlushMessageAsync(session);
        await SealThoughtAsync(session);
        session.EndTurn();
        if (session.PendingStop || _disposing) return; // StopSessionAsync publica Stopped.

        if (failure is not null)
            await PublishStatusAsync(session, "Failed", failure, CancellationToken.None);
        else
            await PublishStatusAsync(session, "Idle", null, CancellationToken.None);
    }

    // ============================ read loop ============================

    private async Task ReadLoopAsync(GrokSession session, Process process)
    {
        try
        {
            while (!_disposing && await process.StandardOutput.ReadLineAsync() is { } line)
            {
                try { await HandleMessageAsync(session, ParseRpcMessage(line)); }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Fallo procesando mensaje grok sesion={Session}.",
                        session.InternalSessionId);
                }
            }
        }
        catch (Exception ex) when (!_disposing)
        {
            _logger.LogWarning(ex, "Lectura stdout grok interrumpida sesion={Session}.", session.InternalSessionId);
        }

        // EOF: las peticiones en vuelo (incluido el session/prompt del turno) fallan y ObserveTurnAsync
        // publica Failed; el historial sigue resumible via session/load.
        session.FailPending(new InvalidOperationException("grok cli exited"));
        _sessions.TryRemove(new KeyValuePair<string, GrokSession>(session.InternalSessionId, session));
    }

    private async Task HandleMessageAsync(GrokSession session, GrokRpcMessage? message)
    {
        switch (message?.Kind)
        {
            case GrokRpcKind.Result when message.Id is long resultId:
                session.CompletePending(resultId, message.Payload);
                break;

            case GrokRpcKind.Error when message.Id is long errorId:
                session.FailPending(errorId, new InvalidOperationException(message.ErrorMessage ?? "error grok"));
                break;

            case GrokRpcKind.Notification when message.Method == "session/update":
                var update = ParseSessionUpdate(message.Payload);
                if (update.Kind == GrokUpdateKind.AgentMessageChunk)
                {
                    session.AppendChunk(update.Text!);
                }
                else if (update.Kind == GrokUpdateKind.AgentThoughtChunk)
                {
                    // Thought NO cierra el mensaje de agente; stream reasoning propio.
                    if (!session.Replaying)
                    {
                        var thoughtId = session.CurrentThoughtMessageId
                            ??= $"grok:{session.PromptId}:{session.NextBlockOrdinal()}:thought";
                        session.Output?.AppendDelta(thoughtId, "reasoning", update.Text!);
                    }
                }
                else
                {
                    await FlushMessageAsync(session);
                    // Al cerrar por tool/otro, sella thought abierto si lo hay.
                    await SealThoughtAsync(session);
                    if (update.Kind == GrokUpdateKind.ToolCall)
                    {
                        // MessageId estable por toolCallId (part + final comparten el mismo mensaje logico).
                        var toolKey = update.ToolCallId ?? session.NextToolIndex().ToString();
                        var toolMsgId = $"grok:{session.PromptId}:tool:{toolKey}";
                        if (!session.Replaying && session.Output is not null)
                        {
                            // El estado del cierre viaja al final del Detail (convenio compartido con
                            // codex): el desktop pinta el verbo en rojo sin columna extra.
                            var toolStream = GrokToolStream(update);
                            var toolTitle = AgentToolRows.SingleLine(update.Title ?? "herramienta");
                            if (!update.Completed && session.OpenToolRows.Add(toolKey))
                                await session.Output.PublishTool(toolMsgId, toolStream, toolTitle,
                                    AgentToolRows.Cap(update.Detail), phase: "part");
                            if (update.Completed)
                                await session.Output.PublishTool(toolMsgId, toolStream, toolTitle,
                                    AgentToolRows.WithStatus(update.Detail, !update.Failed), phase: "final");
                        }
                        if (!string.IsNullOrWhiteSpace(update.ToolCallId) && update.Changes is { Count: > 0 })
                            session.RememberToolChanges(update.ToolCallId, update.Changes);
                        if (update.Completed)
                        {
                            var changes = !string.IsNullOrWhiteSpace(update.ToolCallId)
                                ? session.TakeToolChanges(update.ToolCallId!, update.Changes)
                                : update.Changes ?? [];
                            var dedupId = update.ToolCallId ?? string.Join('|', changes.Select(x => x.Path));
                            if (changes.Count > 0 && session.PublishedToolCalls.Add(dedupId))
                                await WithBusinessAsync((business, ct) => business.PublishSessionFileChangesAsync(session.InternalSessionId,
                                    $"grok:{session.GrokSessionId}:{update.ToolCallId ?? session.NextToolIndex().ToString()}", changes, session.Cwd, ct), CancellationToken.None);
                        }
                    }
                }
                break;

            case GrokRpcKind.Request when message.Id is long requestId:
                await AnswerAgentRequestAsync(session, requestId, message.Method, message.Payload);
                break;
        }
    }

    // El agente hace de cliente para permisos y (si se declararan) fs/terminal. Con --always-approve
    // los permisos no deberian llegar; se responde igualmente para no colgar el turno.
    private async Task AnswerAgentRequestAsync(GrokSession session, long requestId, string? method,
        JsonElement parameters)
    {
        try
        {
            if (method == "session/request_permission")
            {
                var optionId = SelectPermissionOption(parameters);
                var response = optionId is null
                    ? BuildResultJson(requestId, new { outcome = new { outcome = "cancelled" } })
                    : BuildResultJson(requestId, new { outcome = new { outcome = "selected", optionId } });
                await WriteGatedAsync(session, response);
                return;
            }

            await WriteGatedAsync(session,
                BuildErrorJson(requestId, -32601, $"Metodo no soportado por OwlCore: {method}"));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "No se pudo responder a {Method} de grok sesion={Session}.",
                method, session.InternalSessionId);
        }
    }

    private async Task ReadStderrAsync(GrokSession session, Process process)
    {
        try
        {
            while (!_disposing && await process.StandardError.ReadLineAsync() is { } line)
                if (!string.IsNullOrWhiteSpace(line))
                    _logger.LogDebug("grok[{Session}]: {Line}", session.InternalSessionId, line);
        }
        catch { /* proceso muerto */ }
    }

    // ============================ jsonrpc ============================

    // Registra la peticion, la escribe y DEVUELVE la espera (el llamador decide si la observa ya o
    // mas tarde: session/prompt no responde hasta el final del turno).
    private async Task<Task<JsonElement>> DispatchRequestLockedAsync(GrokSession session, string method,
        object? parameters, CancellationToken ct)
    {
        var (id, completion) = session.RegisterRequest();
        try { await session.WriteLineAsync(BuildRequestJson(id, method, parameters), ct); }
        catch { session.FailPending(id, new InvalidOperationException($"No se pudo escribir {method} a grok.")); throw; }
        return completion;
    }

    private async Task<JsonElement> RequestLockedAsync(GrokSession session, string method, object? parameters,
        CancellationToken ct)
    {
        var completion = await DispatchRequestLockedAsync(session, method, parameters, ct);
        return await completion.WaitAsync(TimeSpan.FromSeconds(60), ct);
    }

    private async Task WriteGatedAsync(GrokSession session, string json)
    {
        await session.Gate.WaitAsync(CancellationToken.None);
        try { await session.WriteLineAsync(json, CancellationToken.None); }
        finally { session.Gate.Release(); }
    }

    // ============================ helpers ============================

    private async Task FlushMessageAsync(GrokSession session)
    {
        var text = session.TakeMessage();
        if (text is null) return;
        // MessageId estable por tramo de agente dentro del turno.
        var messageId = session.CurrentAgentMessageId
            ??= $"grok:{session.PromptId}:{session.NextBlockOrdinal()}";
        if (session.Output is not null)
        {
            // Seal con sufijo siempre "" (los deltas ya acumularon el texto; canonico = acumulado).
            await session.Output.Seal(messageId, "agent", canonico: text);
        }
        else
        {
            await PublishOutputAsync(session,
                $"grok:{session.GrokSessionId}:{session.PromptId}:{session.NextMessageIndex()}", text);
        }
        session.CurrentAgentMessageId = null;
    }

    private async Task SealThoughtAsync(GrokSession session)
    {
        if (session.CurrentThoughtMessageId is null || session.Output is null) return;
        await session.Output.Seal(session.CurrentThoughtMessageId, "reasoning", canonico: null);
        session.CurrentThoughtMessageId = null;
    }

    // Categoria ACP -> stream del desplegable. Sin kind se intenta adivinar por el titulo.
    private static string GrokToolStream(GrokUpdate update) => update.ToolKind?.Trim().ToLowerInvariant() switch
    {
        "execute" => AgentToolRows.Command,
        "search" or "fetch" => AgentToolRows.Search,
        null or "" => AgentToolRows.StreamFor(update.Title),
        _ => AgentToolRows.Tool
    };

    private SessionOutputWriter CreateOutputWriter(GrokSession session)
        => new(session.InternalSessionId, session.GrokSessionId, "grok",
            (evt, token) => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(evt, ct), token),
            _logger);

    private void RemoveAndKill(string internalSessionId)
    {
        if (_sessions.TryRemove(internalSessionId, out var session)) session.KillProcess();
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
        => _resolvedExe ??= AgentCliLauncher.ResolveExe(_options.GrokExePath,
            OperatingSystem.IsWindows() ? ["grok.exe", "grok.cmd"] : ["grok"],
            [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".grok", "bin", "grok.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "npm", "grok.cmd")
            ]);

    private static string ResolveWorkingDirectory(string? worktree, string repo)
    {
        var cwd = Path.GetFullPath(!string.IsNullOrWhiteSpace(worktree) ? worktree! : repo);
        if (!Directory.Exists(cwd)) throw new DirectoryNotFoundException($"No existe cwd grok: {cwd}");
        return cwd;
    }

    private Task PublishOutputAsync(GrokSession session, string sourceEventId, string text)
        => WithBusinessAsync((business, ct) => business.OnSessionOutputAsync(new SessionOutputEvent
        {
            InternalSessionId = session.InternalSessionId,
            ExternalSessionId = session.GrokSessionId,
            Seq = 0,
            SourceEventId = sourceEventId,
            Stream = "agent",
            Chunk = text.TrimEnd(),
            Ts = DateTime.UtcNow
        }, ct), CancellationToken.None);

    private Task PublishStatusAsync(GrokSession session, string status, string? reason, CancellationToken ct)
        => PublishStatusForIdAsync(session.InternalSessionId, session.GrokSessionId, status, reason, ct);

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

    private sealed class GrokSession(string internalSessionId)
    {
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
        private readonly StringBuilder _message = new();
        private long _nextRequestId;
        private int _messageIndex;
        private int _blockOrdinal;
        private Process? _process;
        private StreamWriter? _stdin;

        public string InternalSessionId { get; } = internalSessionId;
        public string? GrokSessionId { get; set; }
        public string? Cwd { get; set; }
        public SessionOutputWriter? Output { get; set; }
        public string? CurrentAgentMessageId { get; set; }
        public string? CurrentThoughtMessageId { get; set; }
        public HashSet<string> PublishedToolCalls { get; } = new(StringComparer.Ordinal);
        public HashSet<string> OpenToolRows { get; } = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<SessionFileChangePayload>> fileTools = new(StringComparer.Ordinal);
        private int toolIndex;
        public int NextToolIndex() => Interlocked.Increment(ref toolIndex);
        public int NextBlockOrdinal() => Interlocked.Increment(ref _blockOrdinal);
        public string? PromptId { get; private set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public Task? ReaderTask { get; set; }
        public Task? StderrTask { get; set; }
        public volatile bool TurnActive;
        public volatile bool PendingStop;

        public void RememberToolChanges(string id, IEnumerable<SessionFileChangePayload> changes)
        {
            if (!fileTools.TryGetValue(id, out var current)) fileTools[id] = current = [];
            foreach (var change in changes)
            {
                var index = current.FindIndex(value => string.Equals(value.Path, change.Path, StringComparison.OrdinalIgnoreCase));
                if (index >= 0) current[index] = change;
                else current.Add(change);
            }
        }

        public List<SessionFileChangePayload> TakeToolChanges(string id, List<SessionFileChangePayload>? fallback)
        {
            if (fileTools.Remove(id, out var changes)) return changes;
            return fallback ?? [];
        }
        // Replay de session/load: los session/update reemitidos ya estan persistidos, no se publican.
        public volatile bool Replaying;
        public DateTime LastActivityUtc { get; private set; } = DateTime.UtcNow;
        public TaskCompletionSource<bool> TurnDone { get; private set; } = CreateTcs();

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
            var stdin = _stdin ?? throw new InvalidOperationException("Proceso grok no iniciado.");
            return stdin.WriteLineAsync(json.AsMemory(), ct);
        }

        public (long Id, Task<JsonElement> Completion) RegisterRequest()
        {
            var id = Interlocked.Increment(ref _nextRequestId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            return (id, tcs.Task);
        }

        public void CompletePending(long id, JsonElement result)
        {
            if (_pending.TryRemove(id, out var tcs)) tcs.TrySetResult(result);
        }

        public void FailPending(long id, Exception error)
        {
            if (_pending.TryRemove(id, out var tcs)) tcs.TrySetException(error);
        }

        public void FailPending(Exception error)
        {
            foreach (var id in _pending.Keys.ToList()) FailPending(id, error);
        }

        public void AppendChunk(string text)
        {
            if (Replaying) return;
            lock (_message) _message.Append(text);
            // Tambien streaming part rows.
            var messageId = CurrentAgentMessageId
                ??= $"grok:{PromptId}:{NextBlockOrdinal()}";
            Output?.AppendDelta(messageId, "agent", text);
            LastActivityUtc = DateTime.UtcNow;
        }

        // Cierra el mensaje en curso; null si no habia texto util pendiente.
        public string? TakeMessage()
        {
            lock (_message)
            {
                var text = _message.ToString();
                _message.Clear();
                return string.IsNullOrWhiteSpace(text) ? null : text;
            }
        }

        public int NextMessageIndex() => Interlocked.Increment(ref _messageIndex);

        public void BeginTurn(string promptId)
        {
            PromptId = promptId;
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

        public void KillProcess()
        {
            var process = _process;
            _process = null;
            _stdin = null;
            FailPending(new InvalidOperationException("proceso grok terminado"));
            if (process is null) return;
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
            process.Dispose();
        }

        private static TaskCompletionSource<bool> CreateTcs()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record NativeIndexCacheEntry(string Path, DateTime Mtime, DateTime ExpiresAt, int Limit,
        IReadOnlyList<NativeAgentSessionData> Sessions);
}

public enum GrokRpcKind { Result, Error, Notification, Request }

public sealed record GrokRpcMessage(GrokRpcKind Kind, long? Id = null, string? Method = null,
    JsonElement Payload = default, string? ErrorMessage = null);

public enum GrokUpdateKind { AgentMessageChunk, AgentThoughtChunk, ToolCall, Other }

public sealed record GrokUpdate(GrokUpdateKind Kind, string? Text = null, string? ToolCallId = null,
    bool Completed = false, List<SessionFileChangePayload>? Changes = null,
    string? Title = null, string? Detail = null, bool Failed = false, string? ToolKind = null);
