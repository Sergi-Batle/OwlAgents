namespace OwlAgents.Core.Audit;

public static class AuditSummary
{
    public static string Describe(AuditSessionsResult r) => string.Join(Environment.NewLine,
        new[] { $"{r.Count}/{r.TotalMatched} local transcripts; offset={r.Offset}; next={r.NextOffset?.ToString() ?? "end"}" }
            .Concat(r.Sessions.Select(s => $"{s.Id}\t{s.LastEventAt:O}\t{s.Cwd}\t{s.Model}"))
            .Append(Coverage(r.Coverage)));
    public static string Describe(AuditSearchResult r) => string.Join(Environment.NewLine,
        new[] { $"{r.Count}/{r.TotalMatched} events; offset={r.Offset}; next={r.NextOffset?.ToString() ?? "end"}" }
            .Concat(r.Events.Select(Event)).Append(Coverage(r.Coverage)));
    public static string Describe(AuditSessionResult r) => string.Join(Environment.NewLine,
        new[] { $"{r.Session.Id}: {r.Count}/{r.TotalMatched} events; offset={r.Offset}; next={r.NextOffset?.ToString() ?? "end"}" }
            .Append(Usage(r.Session.Usage)).Concat(r.Events.Select(Event)).Append(Coverage(r.Coverage)));
    public static string Describe(AuditStatsResult r) => string.Join(Environment.NewLine,
        new[] { $"{r.SessionCount} transcripts; {r.EventCount} events; {r.ToolCallCount} tool calls; {r.FailureCount} failures; {r.RecoveredFailureCount} recovered failures; {r.SkillAttributionCount} skill attributions" }
            .Append(Usage(r.Usage))
            .Concat(r.Tools.Select(t => $"tool {t.Key}\t{t.Value}"))
            .Concat(r.NestedToolCalls.Select(t => $"nested tool {t.Key}\theuristic={t.Value}"))
            .Concat(r.Skills.Select(s => $"skill {s.Skill}\texact={s.Exact}\tstrong={s.Strong}\theuristic={s.Heuristic}"))
            .Concat(r.Tickets.Select(t => $"ticket {t.Ticket}\tevents={t.EventCount}"))
            .Append(Coverage(r.Coverage)));
    private static string Usage(AuditUsage? u)
    {
        if (u is null) return "usage: unknown (no supported usage records)";
        static string Number<T>(T? value) where T : struct, IFormattable =>
            value?.ToString(null, System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
        return $"usage {u.Source}; records={u.RecordCount}; input={Number(u.InputTokens)}; output={Number(u.OutputTokens)}; " +
            $"cacheRead={Number(u.CacheReadTokens)}; cacheWrite={Number(u.CacheWriteTokens)}; reasoning={Number(u.ReasoningTokens)} " +
            $"({u.ReasoningRecordCount}/{u.RecordCount} records); total={Number(u.TotalTokens)}; costUsd={Number(u.CostUsd)} " +
            $"({u.CostRecordCount}/{u.RecordCount} records)";
    }
    private static string Event(AuditEvent e) =>
        $"{e.SessionId}\t{e.Timestamp:O}\t{e.Kind}\t{e.Tool}\tfailed={e.IsFailure?.ToString() ?? "unknown"}\trecovered={e.Recovered}\t{e.SourceFile}:{e.Line}" +
        Environment.NewLine + e.Text[..Math.Min(e.Text.Length, 500)] +
        (e.Skills.Count == 0 ? "" : Environment.NewLine + string.Join(", ", e.Skills.Select(s => $"skill={s.Skill} ({s.Confidence}, {s.Basis})")));
    private static string Coverage(AuditCoverage c) => $"scanned={c.ScannedFiles}; diagnostics={c.DiagnosticCount}" +
        (c.DiagnosticCount == 0 ? "" : Environment.NewLine + string.Join(Environment.NewLine,
            c.Diagnostics.Take(5).Select(d => $"{d.Code}: {d.SourceFile}:{d.Line}")));
}
