using System.Text.Json;
using System.Text.RegularExpressions;

namespace OwlAgents.Core.Audit;

/// <summary>Syntax evidence only: code-mode input does not prove execution.</summary>
internal static class AuditNestedTools
{
    private static readonly Regex Call = new(
        @"(?<![\w$.])tools\s*\.\s*mcp__(?<server>[A-Za-z0-9_]+?)__(?<tool>[A-Za-z0-9_]+)\s*\(",
        RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<AuditNestedTool> ForCall(AuditEvent e, JsonElement arguments)
    {
        var leaf = e.Tool?.Split('.').Last();
        if (e.Provider != "codex" || leaf is not ("exec" or "local_shell" or "shell" or "exec_command" or "shell_command" or "run_shell_command"))
            return [];
        var input = arguments.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null
            ? e.Text : string.Join("\n", Strings(arguments));
        return Call.Matches(input).Select(m => new AuditNestedTool(
            m.Groups["server"].Value, m.Groups["tool"].Value, "heuristic",
            new(e.SourceFile, e.Line, "code_mode_call_syntax", m.Value))).ToArray();
    }

    private static IEnumerable<string> Strings(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) yield return value.GetString()!;
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var child in value.EnumerateArray())
                foreach (var text in Strings(child)) yield return text;
        else if (value.ValueKind == JsonValueKind.Object)
            foreach (var child in value.EnumerateObject())
                foreach (var text in Strings(child.Value)) yield return text;
    }
}
