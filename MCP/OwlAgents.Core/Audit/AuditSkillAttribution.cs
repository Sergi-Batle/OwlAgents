using System.Text.RegularExpressions;

namespace OwlAgents.Core.Audit;

internal static class AuditSkillAttribution
{
    private static readonly Regex SkillPath = new(
        @"(?:[A-Za-z]:)?[^\s\""'<>]*[\\/](?<name>[\w.:-]+)[\\/]SKILL\.md\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private static readonly Regex Mention = new(@"(?:\$(?<name>[\w.-]+)|/skill:(?<name>[\w.:-]+))",
        RegexOptions.Compiled | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1));
    private static readonly Regex ReadCommand = new(@"(?:\bGet-Content\b|\b(?:cat|type)\s+|\b(?:read_file|readFileSync|ctx_execute_file)\s*\()",
        RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(1));
    private static readonly Regex NestedSkillRead = new(
        @"\b(?:[\w_]*owl_skill_read)\s*\(\s*\{\s*[\""']?name[\""']?\s*:\s*[\""'](?<name>[\w.:-]+)[\""']",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<AuditSkillUse> ForCall(AuditEvent e, System.Text.Json.JsonElement arguments)
    {
        var uses = new List<AuditSkillUse>();
        var tool = e.Tool ?? "";
        if (tool.Equals("Skill", StringComparison.OrdinalIgnoreCase) && AuditParser.String(arguments, "skill") is { } skill)
            Add(uses, e, skill, "exact", "invocation", "structured_skill_invocation", skill);
        if (tool.EndsWith("owl_skill_read", StringComparison.OrdinalIgnoreCase) && AuditParser.String(arguments, "name") is { } name)
            Add(uses, e, name, "strong", "read_request", "structured_skill_read", name);
        var leaf = tool.Split('.').Last();
        var readsFile = leaf.Equals("read", StringComparison.OrdinalIgnoreCase) || leaf == "read_file" || tool.EndsWith("ctx_execute_file", StringComparison.OrdinalIgnoreCase);
        var shell = new[] { "Bash", "PowerShell", "exec_command", "shell_command", "local_shell", "exec" }.Contains(leaf, StringComparer.OrdinalIgnoreCase);
        var paths = readsFile ? new[] { "file_path", "path", "filename", "filePath" }
            .Select(k => AuditParser.String(arguments, k)).Where(p => p is not null).Select(p => p!).ToArray() : [];
        var expressions = readsFile ? paths : shell && ReadCommand.IsMatch(e.Text) ? new[] { e.Text.Replace("\\\\", "\\") } : [];
        foreach (var expression in expressions)
        {
            foreach (Match m in SkillPath.Matches(expression))
                Add(uses, e, m.Groups["name"].Value, leaf == "exec" ? "heuristic" : "strong", "read_request",
                    leaf == "exec" ? "nested_code_skill_read_expression" : "skill_document_read_request", m.Value);
        }
        // Code mode records the wrapper, not whether every nested JS call actually ran.
        if (leaf == "exec")
            foreach (Match m in NestedSkillRead.Matches(e.Text))
                Add(uses, e, m.Groups["name"].Value, "heuristic", "read_request", "nested_code_skill_read_expression", m.Value);
        return uses.DistinctBy(u => (u.Skill, u.Confidence, u.Evidence.Reason)).ToArray();
    }

    public static IReadOnlyList<AuditSkillUse> ForMessage(AuditEvent e)
    {
        if (e.Kind != "message" || e.Role is not ("user" or "assistant")) return [];
        // Catalogues/instruction blocks embedded in user messages are context, not usage evidence.
        if (e.Text.Contains("<skills_instructions>", StringComparison.OrdinalIgnoreCase) ||
            e.Text.Contains("<available_skills>", StringComparison.OrdinalIgnoreCase) ||
            e.Text.Contains("### Available skills", StringComparison.OrdinalIgnoreCase)) return [];
        var uses = new List<AuditSkillUse>();
        foreach (Match m in Mention.Matches(e.Text))
            Add(uses, e, m.Groups["name"].Value, "heuristic", "mention", "message_skill_mention", m.Value);
        return uses.DistinctBy(u => u.Skill).ToArray();
    }

    private static void Add(List<AuditSkillUse> uses, AuditEvent e, string name, string confidence,
        string basis, string reason, string excerpt) => uses.Add(new(name, confidence, basis,
            new(e.SourceFile, e.Line, reason, excerpt[..Math.Min(excerpt.Length, 400)])));
}
