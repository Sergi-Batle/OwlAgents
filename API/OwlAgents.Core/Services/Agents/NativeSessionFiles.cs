using System.Text.Json;
using System.Collections.Concurrent;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Lectura best-effort: archivos bloqueados/corruptos se ignoran. No se sigue ningún contenido del
// archivo como instrucción; únicamente se usan campos conocidos para presentar sesión nativa.
public static class NativeSessionFiles
{
    private static readonly ConcurrentDictionary<string, NativeListCacheEntry> ListCache =
        new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<NativeAgentSessionData> ListJsonl(string provider, string root, int limit,
        Func<string, string>? externalId = null)
    {
        if (!Directory.Exists(root)) return [];
        var sessions = new List<NativeAgentSessionData>();
        try
        {
            var files = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Take(Math.Clamp(limit * 4, 20, 400))
                .ToList();
            var fingerprint = $"{files.Count}:{files.Sum(info => info.Length)}:{files.FirstOrDefault()?.LastWriteTimeUtc.Ticks ?? 0}";
            var cacheKey = $"{provider}|{Path.GetFullPath(root)}|{Math.Clamp(limit, 1, 100)}";
            if (ListCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > DateTime.UtcNow &&
                string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal))
                return cached.Sessions;

            foreach (var info in files)
            {
                try
                {
                    var file = info.FullName;
                    var data = Read(provider, file, externalId?.Invoke(file) ?? Path.GetFileNameWithoutExtension(file));
                    if (data is not null) sessions.Add(data);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                catch (JsonException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var result = sessions.Where(value => !string.IsNullOrWhiteSpace(value.ExternalSessionId))
            .GroupBy(value => value.ExternalSessionId, StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(value => value.UpdatedAt).First())
            .OrderByDescending(value => value.UpdatedAt).Take(Math.Clamp(limit, 1, 100)).ToList();
        try
        {
            var files = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .Select(path => new FileInfo(path)).OrderByDescending(info => info.LastWriteTimeUtc)
                .Take(Math.Clamp(limit * 4, 20, 400)).ToList();
            var fingerprint = $"{files.Count}:{files.Sum(info => info.Length)}:{files.FirstOrDefault()?.LastWriteTimeUtc.Ticks ?? 0}";
            var cacheKey = $"{provider}|{Path.GetFullPath(root)}|{Math.Clamp(limit, 1, 100)}";
            ListCache[cacheKey] = new NativeListCacheEntry(fingerprint, DateTime.UtcNow.AddSeconds(30), result);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return result;
    }

    private static NativeAgentSessionData? Read(string provider, string file, string fallbackId)
    {
        string? id = null, cwd = null, title = null, preview = null;
        var seen = 0;
        foreach (var line in File.ReadLines(file))
        {
            if (++seen > 5000) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            id ??= FindString(root, "session_id") ?? FindString(root, "sessionId") ?? FindString(root, "thread_id");
            cwd ??= FindString(root, "cwd") ?? FindString(root, "working_directory");
            title ??= FindString(root, "title") ?? FindString(root, "name");
            preview = FindText(root) ?? preview;
        }
        var info = new FileInfo(file);
        return new NativeAgentSessionData
        {
            Provider = provider,
            ExternalSessionId = id ?? fallbackId,
            Title = title,
            Preview = preview ?? "",
            Cwd = cwd ?? "",
            CreatedAt = info.CreationTimeUtc,
            UpdatedAt = info.LastWriteTimeUtc,
            Status = "idle"
        };
    }

    public static IReadOnlyList<NativeSessionTranscriptItem> ReadTranscript(string root,
        string externalSessionId, int maxItems = 1000)
    {
        if (!Directory.Exists(root) || string.IsNullOrWhiteSpace(externalSessionId)) return [];
        try
        {
            var candidates = Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories)
                .Where(file => string.Equals(Path.GetFileNameWithoutExtension(file), externalSessionId,
                                   StringComparison.Ordinal) ||
                               string.Equals(Path.GetDirectoryName(file), externalSessionId,
                                   StringComparison.OrdinalIgnoreCase) ||
                               FileDeclaresSession(file, externalSessionId))
                .OrderBy(File.GetLastWriteTimeUtc)
                .Take(8)
                .ToList();
            return ReadTranscriptFiles(candidates, maxItems);
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Transcript de una lista de ficheros ya resuelta. Los proveedores que saben donde vive su
    /// transcript (grok lo guarda en <c>&lt;cwd&gt;/&lt;id&gt;/chat_history.jsonl</c>) lo pasan
    /// directamente en vez de depender del emparejamiento por nombre.
    /// </summary>
    public static IReadOnlyList<NativeSessionTranscriptItem> ReadTranscriptFiles(
        IEnumerable<string> files, int maxItems = 1000)
    {
        try
        {
            var result = new List<NativeSessionTranscriptItem>();
            foreach (var file in files)
            {
                var lineNumber = 0;
                foreach (var line in File.ReadLines(file))
                {
                    if (++lineNumber > 5000 || result.Count >= maxItems) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var node = doc.RootElement;
                        var role = NormalizeRole(FindString(node, "role") ?? DirectString(node, "type"));
                        if (role is null) continue;
                        var text = ExtractMessageText(node);
                        if (string.IsNullOrWhiteSpace(text) && ContainsHistoricalImage(node))
                            text = "[imagen histórica no importada]";
                        if (string.IsNullOrWhiteSpace(text)) continue;
                        var source = FindString(node, "uuid") ?? FindString(node, "id") ??
                                     $"{Path.GetFileNameWithoutExtension(file)}:{lineNumber}";
                        result.Add(new NativeSessionTranscriptItem(source, role, text!,
                            Ts: ParseTimestamp(FindString(node, "timestamp") ?? FindString(node, "created_at"))));
                    }
                    catch (JsonException) { }
                }
            }
            return result;
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    /// <summary>
    /// Primer texto util de una linea de transcript, sin recortar (lo usan los previews del rail,
    /// que primero limpian el contexto inyectado del proveedor y recortan al final).
    /// </summary>
    internal static string? FindFirstText(JsonElement node)
    {
        var text = FindString(node, "text") ?? FindString(node, "content") ?? FindString(node, "message");
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static bool FileDeclaresSession(string file, string externalSessionId)
    {
        try
        {
            foreach (var line in File.ReadLines(file).Take(80))
            {
                using var doc = JsonDocument.Parse(line);
                var id = FindString(doc.RootElement, "session_id") ??
                         FindString(doc.RootElement, "sessionId") ??
                         FindString(doc.RootElement, "thread_id");
                if (string.Equals(id, externalSessionId, StringComparison.Ordinal)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return false;
    }

    private static string? DirectString(JsonElement node, string name)
        => node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var value) &&
           value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? NormalizeRole(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "user" or "human" => "user",
        "assistant" or "agent" => "agent",
        _ => null
    };

    private static string? ExtractMessageText(JsonElement node)
    {
        if (node.ValueKind != JsonValueKind.Object) return null;
        if (node.TryGetProperty("message", out var message))
        {
            if (message.ValueKind == JsonValueKind.String) return message.GetString();
            var fromMessage = CollectText(message);
            if (!string.IsNullOrWhiteSpace(fromMessage)) return fromMessage;
        }
        return CollectText(node);
    }

    private static string? CollectText(JsonElement node)
    {
        var parts = new List<string>();
        Collect(node, parts);
        return parts.Count == 0 ? null : string.Join("\n", parts);

        static void Collect(JsonElement current, List<string> target)
        {
            if (current.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in current.EnumerateObject())
                {
                    if (string.Equals(property.Name, "text", StringComparison.OrdinalIgnoreCase) &&
                        property.Value.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(property.Value.GetString()))
                        target.Add(property.Value.GetString()!);
                    else if (property.NameEquals("content") && property.Value.ValueKind == JsonValueKind.String &&
                             !string.IsNullOrWhiteSpace(property.Value.GetString()))
                        target.Add(property.Value.GetString()!);
                    else if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        Collect(property.Value, target);
                }
            }
            else if (current.ValueKind == JsonValueKind.Array)
                foreach (var child in current.EnumerateArray()) Collect(child, target);
        }
    }

    private static bool ContainsHistoricalImage(JsonElement node)
        => node.ValueKind switch
        {
            JsonValueKind.Object => node.EnumerateObject().Any(property =>
                (property.NameEquals("type") && property.Value.ValueKind == JsonValueKind.String &&
                 (property.Value.GetString()?.Contains("image", StringComparison.OrdinalIgnoreCase) ?? false)) ||
                ContainsHistoricalImage(property.Value)),
            JsonValueKind.Array => node.EnumerateArray().Any(ContainsHistoricalImage),
            _ => false
        };

    private static DateTime? ParseTimestamp(string? value)
        => DateTime.TryParse(value, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed)
            ? parsed.ToUniversalTime()
            : null;

    private static string? FindString(JsonElement node, string name)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in node.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) &&
                    property.Value.ValueKind == JsonValueKind.String)
                    return property.Value.GetString();
                if (property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array &&
                    FindString(property.Value, name) is { } nested) return nested;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
            foreach (var child in node.EnumerateArray()) if (FindString(child, name) is { } nested) return nested;
        return null;
    }

    private static string? FindText(JsonElement node)
    {
        var text = FindString(node, "text") ?? FindString(node, "content") ?? FindString(node, "message");
        return string.IsNullOrWhiteSpace(text) ? null : text.Length <= 500 ? text : text[..500];
    }

    private sealed record NativeListCacheEntry(string Fingerprint, DateTime ExpiresAt,
        IReadOnlyList<NativeAgentSessionData> Sessions);
}
