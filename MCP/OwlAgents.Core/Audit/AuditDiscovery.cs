using System.Buffers;
using System.Text.Json;

namespace OwlAgents.Core.Audit;

internal sealed record AuditDiscoveredSession(AuditSession Session, bool Matches);

/// <summary>
/// Projects only native metadata from UTF-8 records. Reuses a byte buffer, skips content,
/// and never builds JSON documents, events, calls, text or skill attributions.
/// Scanning all metadata keeps timestamps/model/coverage/totals exact even out of order.
/// </summary>
internal static class AuditDiscovery
{
    public static async Task<AuditDiscoveredSession?> ReadAsync(AuditSource source, string file,
        string sourceKey, AuditFilter filter, Action<AuditDiagnostic> diagnostic, CancellationToken cancellationToken)
    {
        string? nativeId = null, rootId = null, parent = null, cwd = null, initialCwd = null, model = null;
        DateTimeOffset? first = null, last = null;
        long line = 0, records = 0;
        var matches = false;
        var internalSessionId = source.InternalSessionId(file);
        var rejected = false;
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        var used = 0;
        void Process(ReadOnlySpan<byte> bytes)
        {
            line++;
            if (line == 1 && bytes.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) bytes = bytes[3..];
            if (bytes.IsEmpty || OnlyWhitespace(bytes)) return;
            Metadata m;
            try { m = Project(bytes); }
            catch (JsonException) { diagnostic(new(source.Provider, file, line, "invalid_json")); return; }
            if (!m.Object) { diagnostic(new(source.Provider, file, line, "non_object_record")); return; }
            records++;
            var time = m.Time ?? m.MessageTime;
            if (time is not null)
            {
                if (first is null || time < first) first = time;
                if (last is null || time > last) last = time;
            }
            cwd = m.Cwd ?? m.PayloadCwd ?? cwd;
            initialCwd ??= cwd;
            model = m.MessageModel ?? m.PayloadModel ?? m.ModelId ?? model;
            if (source.Provider == "claude") nativeId ??= m.SessionId ?? m.SnakeSessionId;
            if (source.Provider == "codex" && m.Type == "session_meta")
            {
                nativeId ??= m.PayloadId ?? m.PayloadSessionId;
                rootId ??= m.PayloadSessionId;
                parent ??= m.ParentThread ?? m.ForkedFrom;
                if (m.ExternalPrefix) diagnostic(new(source.Provider, file, line, "external_history_prefix"));
            }
            if (source.Provider == "pi" && m.Type == "session") { nativeId ??= m.Id; parent ??= m.ParentSession; }
            if (nativeId is not null && filter.Session is { } selector &&
                !selector.Equals(nativeId, StringComparison.OrdinalIgnoreCase) &&
                !selector.Equals(internalSessionId, StringComparison.OrdinalIgnoreCase) &&
                !selector.Equals($"{source.Provider}:{nativeId}:{sourceKey}", StringComparison.OrdinalIgnoreCase))
            { rejected = true; return; }
            if ((filter.Cwd is null || cwd?.Replace('\\', '/').Contains(filter.Cwd.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase) == true) &&
                (filter.From is null || time >= filter.From) && (filter.To is null || time <= filter.To)) matches = true;
        }
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var remaining = stream.Length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (used == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(checked(buffer.Length * 2));
                    Buffer.BlockCopy(buffer, 0, larger, 0, used);
                    ArrayPool<byte>.Shared.Return(buffer);
                    buffer = larger;
                }
                var read = await stream.ReadAsync(buffer.AsMemory(used, (int)Math.Min(buffer.Length - used, remaining)), cancellationToken);
                if (read == 0) break;
                remaining -= read;
                used += read;
                var start = 0;
                int end;
                while ((end = Array.IndexOf(buffer, (byte)'\n', start, used - start)) >= 0)
                {
                    Process(buffer.AsSpan(start, end - start));
                    if (rejected) return null;
                    start = end + 1;
                }
                if (start > 0) { Buffer.BlockCopy(buffer, start, buffer, 0, used - start); used -= start; }
            }
            if (used > 0) Process(buffer.AsSpan(0, used));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { diagnostic(new(source.Provider, file, null, "file_unreadable")); }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        if (records == 0 || rejected) return null;
        var id = $"{source.Provider}:{nativeId ?? "unknown"}:{sourceKey}";
        if (filter.Session is not null && !filter.Session.Equals(id, StringComparison.OrdinalIgnoreCase) &&
            !filter.Session.Equals(nativeId, StringComparison.OrdinalIgnoreCase) &&
            !filter.Session.Equals(internalSessionId, StringComparison.OrdinalIgnoreCase)) return null;
        if (nativeId is null) diagnostic(new(source.Provider, file, null, "missing_session_id"));
        return new(new AuditSession
        {
            Id = id, Provider = source.Provider, NativeSessionId = nativeId, RootSessionId = rootId,
            OwlManaged = source.OwlManaged, InternalSessionId = internalSessionId,
            ParentSessionId = parent, SourceFile = file, Archived = source.Archived, Cwd = initialCwd,
            Model = model, StartedAt = first, LastEventAt = last, RecordCount = records
        }, matches);
    }

    private static bool OnlyWhitespace(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes) if (b is not ((byte)' ' or (byte)'\r' or (byte)'\t')) return false;
        return true;
    }

    private static Metadata Project(ReadOnlySpan<byte> bytes)
    {
        var r = new Utf8JsonReader(bytes);
        var m = new Metadata();
        if (!r.Read()) return m;
        if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); while (r.Read()) { } return m; }
        m.Object = true;
        var container = 0; // 1 payload, 2 message
        while (r.Read())
        {
            if (r.TokenType == JsonTokenType.EndObject && r.CurrentDepth == 1) container = 0;
            if (r.TokenType != JsonTokenType.PropertyName) continue;
            var depth = r.CurrentDepth;
            if (depth == 1 && (r.ValueTextEquals("payload"u8) || r.ValueTextEquals("message"u8)))
            {
                container = r.ValueTextEquals("payload"u8) ? 1 : 2;
                r.Read();
                if (r.TokenType != JsonTokenType.StartObject) { r.Skip(); container = 0; }
                continue;
            }
            var field = r.ValueTextEquals("timestamp"u8) ? 1 : r.ValueTextEquals("type"u8) ? 2 :
                r.ValueTextEquals("cwd"u8) ? 3 : r.ValueTextEquals("id"u8) ? 4 :
                r.ValueTextEquals("sessionId"u8) ? 5 : r.ValueTextEquals("session_id"u8) ? 6 :
                r.ValueTextEquals("model"u8) ? 7 : r.ValueTextEquals("modelId"u8) ? 8 :
                r.ValueTextEquals("parentSession"u8) ? 9 : r.ValueTextEquals("parent_thread_id"u8) ? 10 :
                r.ValueTextEquals("forked_from_id"u8) ? 11 : r.ValueTextEquals("history_base"u8) ? 12 : 0;
            r.Read();
            if (field == 1)
            {
                var time = Timestamp(ref r);
                if (depth == 1) m.Time = time;
                else if (depth == 2 && container == 2) m.MessageTime = time;
            }
            else if (r.TokenType == JsonTokenType.String)
            {
                if (depth == 1)
                {
                    switch (field)
                    {
                        case 2: m.Type = r.GetString(); break;
                        case 3: m.Cwd = r.GetString(); break;
                        case 4: m.Id = r.GetString(); break;
                        case 5: m.SessionId = r.GetString(); break;
                        case 6: m.SnakeSessionId = r.GetString(); break;
                        case 8: m.ModelId = r.GetString(); break;
                        case 9: m.ParentSession = r.GetString(); break;
                    }
                }
                else if (depth == 2 && container == 1)
                {
                    switch (field)
                    {
                        case 3: m.PayloadCwd = r.GetString(); break;
                        case 4: m.PayloadId = r.GetString(); break;
                        case 6: m.PayloadSessionId = r.GetString(); break;
                        case 7: m.PayloadModel = r.GetString(); break;
                        case 10: m.ParentThread = r.GetString(); break;
                        case 11: m.ForkedFrom = r.GetString(); break;
                    }
                }
                else if (depth == 2 && container == 2 && field == 7) m.MessageModel = r.GetString();
            }
            if (depth == 2 && container == 1 && field == 12 && r.TokenType == JsonTokenType.StartObject) m.ExternalPrefix = true;
            r.Skip();
        }
        return m;
    }

    private static DateTimeOffset? Timestamp(ref Utf8JsonReader r)
    {
        if (r.TokenType == JsonTokenType.String && DateTimeOffset.TryParse(r.GetString(), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var date)) return date.ToUniversalTime();
        if (r.TokenType == JsonTokenType.Number && r.TryGetInt64(out var ms) && ms is >= -62135596800000 and <= 253402300799999)
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return null;
    }

    private struct Metadata
    {
        public bool Object, ExternalPrefix;
        public string? Type, Cwd, PayloadCwd, Id, PayloadId, SessionId, SnakeSessionId, PayloadSessionId, ModelId, MessageModel, PayloadModel,
            ParentSession, ParentThread, ForkedFrom;
        public DateTimeOffset? Time, MessageTime;
    }
}
