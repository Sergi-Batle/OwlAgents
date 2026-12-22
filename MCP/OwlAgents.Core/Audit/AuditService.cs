using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace OwlAgents.Core.Audit;

/// <summary>Local, read-only queries. No API client, database or persistent copy of transcripts.</summary>
public sealed class AuditService(AuditOptions options)
{
    public const int MaximumTextLength = 16000;
    private readonly AuditArtifactCache _cache = new(options.MaxCacheBytes);
    internal long CachedBytes => _cache.CachedBytes;
    internal Func<AuditSource, string, Action<AuditDiagnostic>, CancellationToken, Task<AuditArtifact?>> EventReader { get; init; } = AuditParser.ReadAsync;

    public async Task<AuditSessionsResult> SessionsAsync(AuditFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var f = ValidateFilter(filter);
        var coverage = new Coverage();
        var page = new TopPage<AuditSession>(f, Comparer<AuditSession>.Create((a, b) =>
        { var c = Nullable.Compare(b.LastEventAt, a.LastEventAt); return c != 0 ? c : string.CompareOrdinal(a.Id, b.Id); }));
        if (f.Tool is not null || f.Skill is not null || f.Ticket is not null || f.Text is not null || f.FailuresOnly || f.Confidence is not null)
        {
            await foreach (var artifact in Scan(f, coverage, cancellationToken))
                if (artifact.Events.Any(e => Matches(e, f))) page.Add(artifact.Session);
        }
        else
        {
            foreach (var (source, file, key) in Candidates(f, coverage, cancellationToken))
            {
                coverage.ScannedFiles++;
                var discovered = await AuditDiscovery.ReadAsync(source, file, key, f, coverage.Add, cancellationToken);
                if (discovered?.Matches == true) page.Add(discovered.Session);
            }
        }
        return AuditResponseBudget.Page(page.Items, f, coverage.Result, (items, c, cut, _) =>
            new AuditSessionsResult(items, items.Count, page.Total, f.Offset, NextOffset(f.Offset, items.Count, page.Total), c)
            { TruncatedByBytes = cut }, AuditSummary.Describe);
    }

    public async Task<AuditSearchResult> SearchAsync(AuditFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var f = ValidateFilter(filter);
        var coverage = new Coverage();
        var page = EventPage(f);
        await foreach (var artifact in Scan(f, coverage, cancellationToken))
            foreach (var e in artifact.Events.Where(e => Matches(e, f))) page.Add(Trim(e, f.MaxTextLength));
        return AuditResponseBudget.Page(page.Items, f, coverage.Result, (items, c, cut, textLength) =>
            new AuditSearchResult(items.Select(e => Trim(e, textLength)).ToArray(), items.Count, page.Total,
                f.Offset, NextOffset(f.Offset, items.Count, page.Total), c) { TruncatedByBytes = cut }, AuditSummary.Describe);
    }

    public async Task<AuditSessionResult> SessionAsync(string session, int limit = 200, int offset = 0,
        CancellationToken cancellationToken = default, int? maxResponseBytes = null, int maxTextLength = MaximumTextLength)
    {
        if (string.IsNullOrWhiteSpace(session)) throw new ArgumentException("session is required.");
        var f = ValidateFilter(new() { Session = session, Limit = limit, Offset = offset,
            MaxResponseBytes = maxResponseBytes, MaxTextLength = maxTextLength });
        var coverage = new Coverage();
        AuditArtifact? found = null;
        await foreach (var artifact in Scan(f, coverage, cancellationToken))
        {
            if (found is not null) throw new ArgumentException(
                $"Session selector is ambiguous. Use an audit ID from audit sessions: {found.Session.Id}, {artifact.Session.Id}.");
            found = artifact;
        }
        if (found is null) throw new InvalidOperationException("Local audit session not found. Check audit sessions and its coverage diagnostics.");
        // Source order is useful when inspecting a transcript/tree. Search uses newest first.
        var candidates = found.Events.Skip(offset).Take(limit).Select(e => Trim(e, f.MaxTextLength)).ToArray();
        var groups = found.Events.Where(e => e.CallId is not null && e.Kind is "tool_call" or "tool_result")
            .GroupBy(e => e.CallId!).ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        return AuditResponseBudget.Page(candidates, f, coverage.Result, (items, c, cut, textLength) =>
        {
            var events = items.Select(e => Trim(e, textLength)).ToArray();
            var toolCalls = events.Where(e => e.CallId is not null && e.Kind is "tool_call" or "tool_result")
                .GroupBy(e => e.CallId!).Select(g =>
                {
                    var all = groups[g.Key];
                    var call = all.FirstOrDefault(e => e.Kind == "tool_call");
                    // Results outside the event page are reachable via nextOffset, not hidden unbounded payloads.
                    var results = g.Where(e => e.Kind == "tool_result").ToArray();
                    var status = all.Any(e => e.IsFailure == true) ? "failed" : all.Any(e => e.IsFailure == false) ? "succeeded" : "unknown";
                    return new AuditToolCall(g.Key, call?.Tool ?? results.FirstOrDefault()?.Tool ?? "unknown", status,
                        call is null ? null : Trim(call, textLength), results)
                    { ResultsPartial = results.Length != all.Count(e => e.Kind == "tool_result") };
                }).ToList();
            foreach (var call in events.Where(e => e.Kind == "tool_call" && e.CallId is null))
                toolCalls.Add(new(null, call.Tool ?? "unknown", "unknown", call, []));
            return new AuditSessionResult(found.Session, events, toolCalls, events.SelectMany(e => e.Skills).ToArray(), events.Length,
                found.Events.Count, offset, NextOffset(offset, events.Length, found.Events.Count), c) { TruncatedByBytes = cut };
        }, AuditSummary.Describe);
    }

    public async Task<AuditStatsResult> StatsAsync(AuditFilter? filter = null, CancellationToken cancellationToken = default)
    {
        var f = ValidateFilter(filter);
        var coverage = new Coverage();
        int sessions = 0;
        long events = 0, calls = 0, failures = 0, recoveredFailures = 0, uses = 0;
        AuditUsage? usage = null;
        var providers = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var tools = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var nestedTools = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var skills = new SortedDictionary<string, int[]>(StringComparer.OrdinalIgnoreCase);
        var tickets = new SortedDictionary<string, long>(StringComparer.Ordinal);
        await foreach (var artifact in Scan(f, coverage, cancellationToken))
        {
            var matched = artifact.Events.Where(e => Matches(e, f)).ToArray();
            if (matched.Length == 0) continue;
            usage = AuditUsageReader.Add(usage, AuditUsageReader.Total(matched));
            sessions++;
            events += matched.Length;
            providers[artifact.Session.Provider] = providers.GetValueOrDefault(artifact.Session.Provider) + 1;
            failures += matched.Where(e => e.IsFailure == true && !e.Recovered).Select(AuditParser.FailureKey).Distinct().Count();
            recoveredFailures += matched.Where(e => e.IsFailure == true && e.Recovered).Select(AuditParser.FailureKey).Distinct().Count();
            foreach (var e in matched)
            {
                foreach (var ticket in AuditTickets.In(e.Text))
                    tickets[ticket] = tickets.GetValueOrDefault(ticket) + 1;
                if (e.Kind == "tool_call")
                { calls++; tools[e.Tool ?? "unknown"] = tools.GetValueOrDefault(e.Tool ?? "unknown") + 1; }
                foreach (var nested in e.NestedTools.Where(n => f.Tool is null || Equal(f.Tool, e.Tool) ||
                    Equal(f.Tool, n.Tool) || Equal(f.Tool, n.FullName)))
                    nestedTools[nested.FullName] = nestedTools.GetValueOrDefault(nested.FullName) + 1;
                foreach (var use in e.Skills.Where(u => SkillMatches(u, f)))
                {
                    uses++;
                    var skill = AuditSkillNames.Canonical(use.Skill);
                    if (!skills.TryGetValue(skill, out var counts)) skills[skill] = counts = new int[3];
                    counts[use.Confidence == "exact" ? 0 : use.Confidence == "strong" ? 1 : 2]++;
                }
            }
        }
        return new(sessions, events, calls, failures, uses, providers, tools,
            skills.Select(s => new AuditSkillStats(s.Key, s.Value[0], s.Value[1], s.Value[2])).ToArray(),
            tickets.Select(t => new AuditTicketStats(t.Key, t.Value)).ToArray(), coverage.Result)
        { Usage = usage, RecoveredFailureCount = recoveredFailures, NestedToolCallCount = nestedTools.Values.Sum(), NestedToolCalls = nestedTools };
    }

    private async IAsyncEnumerable<AuditArtifact> Scan(AuditFilter f, Coverage coverage,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var (source, file, key) in Candidates(f, coverage, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            coverage.ScannedFiles++;
            if (f.Cwd is not null || f.From is not null || f.To is not null || f.Session is not null && !Qualified(f.Session))
            {
                var discovered = await AuditDiscovery.ReadAsync(source, file, key, f, coverage.Add, cancellationToken);
                if (discovered?.Matches != true) continue;
            }
            var artifact = await _cache.ReadAsync(source, file, EventReader, coverage.Add, cancellationToken);
            if (artifact is not null && (f.Session is null || Equal(f.Session, artifact.Session.Id) ||
                Equal(f.Session, artifact.Session.NativeSessionId) || Equal(f.Session, artifact.Session.InternalSessionId)))
                yield return artifact;
        }
    }

    private IEnumerable<(AuditSource Source, string File, string Key)> Candidates(AuditFilter f, Coverage coverage, CancellationToken cancellationToken)
    {
        foreach (var source in options.Sources.Where(s => EqualOrAbsent(f.Provider, s.Provider)))
        {
            if (f.OwlManaged is { } managed && source.OwlManaged != managed) continue;
            if (f.InternalSessionId is not null && !source.OwlManaged) continue;
            if (f.Session is { } qualified && Qualified(qualified) &&
                !qualified.StartsWith(source.Provider + ":", StringComparison.OrdinalIgnoreCase)) continue;
            // File time only prioritizes I/O; returned dates always come from native records.
            foreach (var file in Files(source, coverage, cancellationToken).OrderByDescending(Modified))
            {
                if (!EqualOrAbsent(f.InternalSessionId, source.InternalSessionId(file))) continue;
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                    OperatingSystem.IsWindows() ? file.ToUpperInvariant() : file)))[..12].ToLowerInvariant();
                if (f.Session is { } selector && Qualified(selector) && !selector.EndsWith(":" + key, StringComparison.OrdinalIgnoreCase)) continue;
                yield return (source, file, key);
            }
        }
    }
    private static bool Qualified(string selector) => Regex.IsMatch(selector, @"^(claude|codex|pi):.+:[a-f0-9]{12}$", RegexOptions.IgnoreCase);
    private static DateTime Modified(string file)
    {
        try { return File.GetLastWriteTimeUtc(file); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    private static IEnumerable<string> Files(AuditSource source, Coverage coverage, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(source.Root))
        { coverage.Add(new(source.Provider, source.Root, null, "source_missing")); yield break; }
        var pending = new Stack<string>();
        pending.Push(source.Root);
        while (pending.TryPop(out var dir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string[] entries;
            try
            {
                if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                { coverage.Add(new(source.Provider, dir, null, "link_skipped")); continue; }
                entries = Directory.GetFileSystemEntries(dir);
                Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { coverage.Add(new(source.Provider, dir, null, "directory_unreadable")); continue; }
            foreach (var entry in entries)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { coverage.Add(new(source.Provider, entry, null, "file_unreadable")); continue; }
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                { coverage.Add(new(source.Provider, entry, null, "link_skipped")); continue; }
                if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                else if (entry.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)) yield return Path.GetFullPath(entry);
            }
        }
    }

    internal static bool Matches(AuditEvent e, AuditFilter f) =>
        ContainsOrAbsent(f.Cwd?.Replace('\\', '/'), e.Cwd?.Replace('\\', '/')) &&
        (EqualOrAbsent(f.Tool, e.Tool) || e.NestedTools.Any(n => Equal(f.Tool, n.Tool) || Equal(f.Tool, n.FullName))) &&
        ContainsOrAbsent(f.Text, e.Text) &&
        (f.Ticket is null || AuditTickets.Matches(f.Ticket, e.Text)) &&
        (!f.FailuresOnly || e.IsFailure == true && (!e.Recovered || f.IncludeRecovered)) &&
        (f.From is null || e.Timestamp >= f.From) && (f.To is null || e.Timestamp <= f.To) &&
        (f.Skill is null && f.Confidence is null || e.Skills.Any(u => SkillMatches(u, f)));

    private static bool SkillMatches(AuditSkillUse use, AuditFilter f) =>
        (f.Skill is null || AuditSkillNames.Canonical(f.Skill) == AuditSkillNames.Canonical(use.Skill)) &&
        EqualOrAbsent(f.Confidence, use.Confidence);
    private static bool Equal(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private static bool EqualOrAbsent(string? filter, string? value) => filter is null || Equal(filter, value);
    private static bool ContainsOrAbsent(string? filter, string? value) =>
        filter is null || value?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;

    private AuditFilter ValidateFilter(AuditFilter? filter)
    {
        var f = (filter ?? new()).Validate();
        if (f.MaxResponseBytes > options.MaxResponseBytes)
            throw new ArgumentException("maxResponseBytes exceeds the configured host cap.");
        return f with { MaxResponseBytes = f.MaxResponseBytes ?? options.MaxResponseBytes };
    }

    private static int? NextOffset(int offset, int count, int total) => offset + count < total ? offset + count : null;

    internal static AuditEvent Trim(AuditEvent e, int maximum = MaximumTextLength)
    {
        if (e.Text.Length <= maximum) return e;
        // Do not split a UTF-16 surrogate pair while truncating Unicode text.
        if (maximum > 0 && char.IsHighSurrogate(e.Text[maximum - 1]) && char.IsLowSurrogate(e.Text[maximum])) maximum--;
        return e with { Text = e.Text[..maximum], TextTruncated = true };
    }

    private static TopPage<AuditEvent> EventPage(AuditFilter f) => new(f, Comparer<AuditEvent>.Create((a, b) =>
    { var c = Nullable.Compare(b.Timestamp, a.Timestamp); return c != 0 ? c : string.CompareOrdinal(a.SessionId + ":" + a.Id, b.SessionId + ":" + b.Id); }));

    private sealed class Coverage
    {
        private readonly List<AuditDiagnostic> diagnostics = [];
        private readonly HashSet<AuditDiagnostic> seen = [];
        private int diagnosticCount;
        public int ScannedFiles { get; set; }
        public void Add(AuditDiagnostic d) { if (!seen.Add(d)) return; diagnosticCount++; if (diagnostics.Count < 100) diagnostics.Add(d); }
        public AuditCoverage Result => new(ScannedFiles, diagnosticCount, diagnostics.ToArray())
        { DiagnosticsTruncated = diagnostics.Count < diagnosticCount };
    }

    private sealed class TopPage<T>(AuditFilter filter, IComparer<T> comparer)
    {
        private readonly SortedSet<T> candidates = new(comparer);
        public int Total { get; private set; }
        public void Add(T value)
        {
            Total++;
            candidates.Add(value);
            if (candidates.Count > filter.Offset + filter.Limit) candidates.Remove(candidates.Max!);
        }
        public IReadOnlyList<T> Items => candidates.Skip(filter.Offset).ToArray();
    }
}
