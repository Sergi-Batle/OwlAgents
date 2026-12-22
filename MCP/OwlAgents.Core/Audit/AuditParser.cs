using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OwlAgents.Core.Audit;

internal sealed record AuditArtifact(AuditSession Session, IReadOnlyList<AuditEvent> Events);

internal static class AuditParser
{
    private static readonly Regex ExitCode = new(
        @"(?:^|\n)\s*(?:Process exited with code|Process exit code:|Exit code:)\s*(?<code>-?\d+)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static async Task<AuditArtifact?> ReadAsync(AuditSource source, string file,
        Action<AuditDiagnostic> diagnostic, CancellationToken cancellationToken)
    {
        string? nativeId = null, rootId = null, parentSession = null, cwd = null, initialCwd = null, model = null;
        DateTimeOffset? first = null, last = null;
        long lineNumber = 0, records = 0;
        var events = new List<AuditEvent>();
        var recoveries = new List<(long Line, string? NativeId, bool Retry)>();
        var turnBoundaries = new List<(long Line, string? NativeId)>();
        var parents = new Dictionary<string, string?>(StringComparer.Ordinal);
        var sourceKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            OperatingSystem.IsWindows() ? Path.GetFullPath(file).ToUpperInvariant() : Path.GetFullPath(file))))[..12].ToLowerInvariant();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var snapshot = new SnapshotStream(stream);
            using var reader = new StreamReader(snapshot, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                lineNumber++;
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument document;
                try { document = JsonDocument.Parse(line); }
                catch (JsonException) { diagnostic(new(source.Provider, file, lineNumber, "invalid_json")); continue; }
                using (document)
                {
                    var r = document.RootElement;
                    if (r.ValueKind != JsonValueKind.Object)
                    { diagnostic(new(source.Provider, file, lineNumber, "non_object_record")); continue; }
                    records++;
                    var type = String(r, "type") ?? "unknown";
                    var p = Property(r, "payload");
                    var m = Property(r, "message");
                    var time = Date(Property(r, "timestamp")) ?? Date(Property(m, "timestamp"));
                    if (time is not null)
                    {
                        if (first is null || time < first) first = time;
                        if (last is null || time > last) last = time;
                    }
                    cwd = String(r, "cwd") ?? String(p, "cwd") ?? cwd;
                    initialCwd ??= cwd;
                    if (source.Provider == "claude") nativeId ??= String(r, "sessionId") ?? String(r, "session_id");
                    if (source.Provider == "codex" && type == "session_meta")
                    {
                        nativeId ??= String(p, "id") ?? String(p, "session_id");
                        rootId ??= String(p, "session_id");
                        parentSession ??= String(p, "parent_thread_id") ?? String(p, "forked_from_id");
                        if (Property(p, "history_base").ValueKind == JsonValueKind.Object)
                            diagnostic(new(source.Provider, file, lineNumber, "external_history_prefix"));
                    }
                    if (source.Provider == "pi" && type == "session")
                    { nativeId ??= String(r, "id"); parentSession ??= String(r, "parentSession"); }
                    var usageValue = source.Provider != "pi" ? default :
                        String(m, "role") == "assistant" ? Property(m, "usage") :
                        type is "usage" or "compaction" or "branch_summary" ? Property(r, "usage") : default;
                    var usage = AuditUsageReader.Read(usageValue,
                        () => diagnostic(new(source.Provider, file, lineNumber, "invalid_usage")));
                    model = String(m, "model") ?? String(p, "model") ?? String(r, "modelId") ?? model;
                    var recordId = String(r, "uuid") ?? String(r, "id") ?? String(p, "id");
                    if (recordId is not null) parents[recordId] = String(r, "parentUuid") ?? String(r, "parentId");
                    var retryType = type == "event_msg" ? String(p, "type") : type;
                    if (source.Provider == "codex" && (type is "turn_context" or "user_message" or "task_started" ||
                        type == "event_msg" && retryType is "user_message" or "task_started"))
                        turnBoundaries.Add((lineNumber, recordId));
                    if (source.Provider is "pi" or "codex" && retryType is "auto_retry_end" or "retry_end" &&
                        (Property(r, "success").ValueKind == JsonValueKind.True || Property(p, "success").ValueKind == JsonValueKind.True))
                        recoveries.Add((lineNumber, recordId, true));
                    var index = 0;
                    AuditEvent Make(string kind, string text = "", string? tool = null, string? callId = null,
                        string? role = null, JsonElement failureData = default)
                    {
                        var outcome = kind == "tool_result" ? Failure(failureData, text) : (Failure: (bool?)null, Reason: (string?)null);
                        return new()
                        {
                        Id = $"{sourceKey}:{lineNumber}:{index++}", SessionId = "", Provider = source.Provider,
                        OwlManaged = source.OwlManaged, InternalSessionId = source.InternalSessionId(file),
                        SourceFile = file, Line = lineNumber, NativeId = String(r, "uuid") ?? String(r, "id") ?? String(p, "id"),
                        ParentId = String(r, "parentUuid") ?? String(r, "parentId"), Cwd = cwd,
                        Timestamp = time, Kind = kind, NativeType = type == "response_item" || type == "event_msg"
                            ? $"{type}/{String(p, "type") ?? "unknown"}" : type,
                        Tool = tool, CallId = callId, Role = role, Text = text,
                        IsFailure = outcome.Failure, FailureEvidence = outcome.Reason, Usage = usage
                        };
                    }
                    void Message(JsonElement message)
                    {
                        var role = String(message, "role") ?? type;
                        if (role == "user" && source.Provider is "pi" or "codex")
                            turnBoundaries.Add((lineNumber, recordId));
                        var content = Property(message, "content");
                        if (role == "toolResult")
                        {
                            events.Add(Make("tool_result", ContentText(content), String(message, "toolName"),
                                String(message, "toolCallId"), role, message));
                            return;
                        }
                        if (content.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var block in content.EnumerateArray())
                            {
                                var bt = String(block, "type");
                                if (bt is "tool_use" or "toolCall")
                                {
                                    var args = Property(block, bt == "tool_use" ? "input" : "arguments");
                                    var e = Make("tool_call", ValueText(args), String(block, "name"), String(block, "id"), role);
                                    events.Add(e with { Skills = AuditSkillAttribution.ForCall(e, args),
                                        NestedTools = AuditNestedTools.ForCall(e, args) });
                                }
                                else if (bt == "tool_result")
                                    events.Add(Make("tool_result", ContentText(Property(block, "content")),
                                        callId: String(block, "tool_use_id"), role: role, failureData: block));
                                else if (bt == "thinking") events.Add(Make("reasoning", String(block, "thinking") ?? "", role: role));
                                else if (bt is "text" or "input_text" or "output_text")
                                {
                                    var e = Make("message", String(block, "text") ?? "", role: role);
                                    events.Add(e with { Skills = AuditSkillAttribution.ForMessage(e) });
                                }
                            }
                        }
                        else if (content.ValueKind == JsonValueKind.String)
                        {
                            var e = Make("message", content.GetString()!, role: role);
                            events.Add(e with { Skills = AuditSkillAttribution.ForMessage(e) });
                        }
                        if (role == "assistant" && String(message, "stopReason") is "error" or "aborted")
                            events.Add(Make("error", String(message, "errorMessage") ?? String(message, "stopReason")!, role: role) with
                                { IsFailure = true, FailureEvidence = "assistant_stop_reason" });
                        else if (role == "assistant" && source.Provider is "pi" or "codex")
                            recoveries.Add((lineNumber, recordId, false));
                    }

                    var before = events.Count;
                    if (source.Provider == "codex")
                    {
                        var pt = String(p, "type");
                        if (type == "response_item")
                        {
                            if (pt == "message") Message(p);
                            else if (pt is "function_call" or "custom_tool_call" or "local_shell_call")
                            {
                                var args = Property(p, pt == "custom_tool_call" ? "input" : pt == "local_shell_call" ? "action" : "arguments");
                                var tool = String(p, "name") ?? (pt == "local_shell_call" ? "local_shell" : "unknown");
                                if (String(p, "namespace") is { } ns) tool = ns + "." + tool;
                                var e = Make("tool_call", ValueText(args), tool, String(p, "call_id") ?? String(p, "id"), "assistant");
                                var parsed = ParseArguments(args);
                                events.Add(e with { Skills = AuditSkillAttribution.ForCall(e, parsed),
                                    NestedTools = AuditNestedTools.ForCall(e, parsed) });
                            }
                            else if (pt is "function_call_output" or "custom_tool_call_output" or "local_shell_call_output")
                            {
                                events.Add(Make("tool_result", ContentText(Property(p, "output")), callId: String(p, "call_id"), failureData: p));
                            }
                            else if (pt == "reasoning") events.Add(Make("reasoning", ContentText(Property(p, "summary"))));
                        }
                        else if (type == "event_msg" && pt is "error" or "turn_aborted")
                            events.Add(Make("error", String(p, "message") ?? String(p, "reason") ?? "") with
                                { IsFailure = true, FailureEvidence = "provider_error_event" });
                        // event_msg user_message/agent_message/item_completed mirror response_item.
                        // Keep their type as metadata, but do not double-count messages or calls.
                    }
                    else if (source.Provider == "pi" && type is "provider_error" or "error")
                        events.Add(Make("error", String(r, "errorMessage") ?? String(r, "message") ?? "") with
                            { IsFailure = true, FailureEvidence = "provider_error_event" });
                    else if (m.ValueKind == JsonValueKind.Object) Message(m);
                    else if (source.Provider == "claude" && type == "system" && String(r, "level") == "error")
                        events.Add(Make("error", String(r, "content") ?? "") with { IsFailure = true, FailureEvidence = "system_error_level" });

                    if (events.Count == before)
                        events.Add(Make("metadata", type is "custom" or "compacted" or "branch_summary" or "compaction"
                            ? String(r, "summary") ?? String(p, "message") ?? "" : ""));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { diagnostic(new(source.Provider, file, null, "file_unreadable")); }
        if (records == 0) return null;
        var sessionId = $"{source.Provider}:{nativeId ?? "unknown"}:{sourceKey}";
        if (nativeId is null) diagnostic(new(source.Provider, file, null, "missing_session_id"));
        var calls = events.Where(e => e.Kind == "tool_call" && e.CallId is not null)
            .GroupBy(e => e.CallId!).ToDictionary(g => g.Key, g => g.Last());
        var results = events.Where(e => e.Kind == "tool_result" && e.CallId is not null)
            .GroupBy(e => e.CallId!).ToDictionary(g => g.Key, g => g.ToArray());
        for (var i = 0; i < events.Count; i++)
        {
            var e = events[i];
            if (e.Kind == "tool_result" && e.CallId is { } rc && calls.TryGetValue(rc, out var call)) e = e with { Tool = e.Tool ?? call.Tool };
            if (e.Kind == "tool_call" && e.CallId is { } cc && results.TryGetValue(cc, out var outputs))
            {
                var failed = outputs.FirstOrDefault(o => o.IsFailure == true);
                var known = failed ?? outputs.LastOrDefault(o => o.IsFailure is not null);
                if (known is not null) e = e with { IsFailure = known.IsFailure, FailureEvidence = known.FailureEvidence };
            }
            if (source.Provider is "pi" or "codex" && e.IsFailure == true &&
                e.FailureEvidence is "assistant_stop_reason" or "provider_error_event")
            {
                // A successful later turn must not erase this turn's failure. Use source
                // sequence for Codex/unlinked Pi records, and ancestry for linked Pi branches.
                var recovery = recoveries.FirstOrDefault(r => r.Line > e.Line &&
                    SameTurn(e, r.Line, r.NativeId, turnBoundaries, parents));
                if (recovery != default) e = e with
                {
                    Recovered = true, RecoveredBySeq = recovery.Line,
                    RecoveryConfidence = recovery.Retry ? "strong" : "heuristic",
                    RecoveryEvidence = new(file, recovery.Line, recovery.Retry ? "retry_end_success" : "later_assistant_without_error",
                        recovery.Retry ? "success=true in the same turn" : "assistant record without error/aborted stopReason in the same turn")
                };
            }
            events[i] = e with { SessionId = sessionId };
        }
        return new(new AuditSession
        {
            Id = sessionId, NativeSessionId = nativeId, RootSessionId = rootId, ParentSessionId = parentSession,
            OwlManaged = source.OwlManaged, InternalSessionId = source.InternalSessionId(file),
            Provider = source.Provider, SourceFile = file, Archived = source.Archived, Cwd = initialCwd,
            Model = model, StartedAt = first, LastEventAt = last, RecordCount = records,
            EventCount = events.Count, ToolCallCount = events.Count(e => e.Kind == "tool_call"),
            FailureCount = events.Where(e => e.IsFailure == true && !e.Recovered).Select(FailureKey).Distinct().Count(),
            RecoveredFailureCount = events.Where(e => e.IsFailure == true && e.Recovered).Select(FailureKey).Distinct().Count(),
            Status = events.Any(e => e.IsFailure == true && !e.Recovered) ? "failed" :
                events.Any(e => e.Recovered) ? "recovered" : "unknown",
            SkillAttributionCount = events.Sum(e => e.Skills.Count), Usage = AuditUsageReader.Total(events)
        }, events);
    }

    private static bool SameTurn(AuditEvent error, long recoveryLine, string? recoveryId,
        IReadOnlyList<(long Line, string? NativeId)> boundaries, IReadOnlyDictionary<string, string?> parents)
    {
        var intervening = boundaries.Where(b => b.Line > error.Line && b.Line <= recoveryLine).ToArray();
        if (error.Provider != "pi" || error.NativeId is null || recoveryId is null)
            return intervening.Length == 0;
        // An unlinked user record cannot safely be assigned to another Pi branch.
        if (intervening.Any(b => b.NativeId is null)) return false;
        var users = intervening.Select(b => b.NativeId!).ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var id = recoveryId;
        while (seen.Add(id) && parents.TryGetValue(id, out var parent) && parent is not null)
        {
            if (users.Contains(id)) return false;
            if (parent == error.NativeId) return true;
            id = parent;
        }
        return false;
    }

    internal static string FailureKey(AuditEvent e) => e.CallId is { } id ? "call:" + id : "event:" + e.Id;
    internal static JsonElement Property(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) ? value : default;
    internal static string? String(JsonElement e, string name) => Property(e, name) is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
    internal static string ValueText(JsonElement e) => e.ValueKind switch
    { JsonValueKind.String => e.GetString() ?? "", JsonValueKind.Undefined or JsonValueKind.Null => "", _ => e.GetRawText() };
    internal static string ContentText(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) return e.GetString() ?? "";
        if (e.ValueKind == JsonValueKind.Array) return string.Join("\n", e.EnumerateArray().Select(ContentText));
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "text", "content", "output" })
                if (Property(e, name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null)) return ContentText(Property(e, name));
            return e.GetRawText();
        }
        return "";
    }
    internal static JsonElement ParseArguments(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return value;
        var text = value.GetString()!.AsSpan().TrimStart();
        if (text.IsEmpty || text[0] is not ('{' or '[')) return default;
        try { using var d = JsonDocument.Parse(value.GetString()!); return d.RootElement.Clone(); }
        catch (JsonException) { return default; }
    }
    private static DateTimeOffset? Date(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(e.GetString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date)) return date.ToUniversalTime();
        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var ms) && ms is >= -62135596800000 and <= 253402300799999)
            return DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return null;
    }
    private static (bool? Failure, string? Reason) Failure(JsonElement e, string text, int depth = 0)
    {
        if (depth > 8) return (null, null);
        (bool? Failure, string? Reason) known = (null, null);
        foreach (var name in new[] { "is_error", "isError" })
            if (Property(e, name).ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (Property(e, name).GetBoolean()) return (true, name);
                known = (false, name);
            }
        foreach (var name in new[] { "exit_code", "exitCode" })
            if (Property(e, name).TryNumber(out var code))
            { if (code != 0) return (true, name); known = (false, name); }
        if (String(e, "status") is "failed" or "error") return (true, "status");
        // Explicit tool status is authoritative; a successfully read document can itself
        // contain examples of nonzero exit codes. Do not reinterpret its body as a failure.
        if (known.Failure is not null) return known;
        if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in e.EnumerateArray())
            {
                var child = Failure(block, ContentText(block), depth + 1);
                if (child.Failure == true) return child;
                if (child.Failure is not null) known = child;
            }
            return known;
        }
        else if (e.ValueKind == JsonValueKind.Object)
        {
            // Actual Codex code-mode output uses arrays of text blocks; text may contain
            // a JSON tool envelope. Inspect envelopes, not arbitrary assistant prose.
            var inspected = false;
            foreach (var name in new[] { "content", "text", "output" })
            {
                var value = Property(e, name);
                if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) continue;
                inspected = true;
                var child = Failure(ParseArguments(value), ContentText(value), depth + 1);
                if (child.Failure == true) return (true, name + "/" + child.Reason);
                if (child.Failure is not null) known = (child.Failure, name + "/" + child.Reason);
            }
            if (inspected) return known;
        }
        // Native tool envelopes sometimes include a textual, explicit process exit status.
        var match = ExitCode.Match(text);
        if (match.Success && long.TryParse(match.Groups["code"].Value, out var exit))
        { if (exit != 0) return (true, "process_exit_code"); known = (false, "process_exit_code"); }
        return known;
    }
    private static bool TryNumber(this JsonElement e, out long value)
    { value = 0; return e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out value); }

    // Freeze the byte boundary so an active writer cannot turn a read into an endless tail.
    private sealed class SnapshotStream(Stream inner) : Stream
    {
        private long remaining = inner.Length;
        public override int Read(byte[] buffer, int offset, int count)
        { var read = inner.Read(buffer, offset, (int)Math.Min(count, remaining)); remaining -= read; return read; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken); remaining -= read; return read; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
