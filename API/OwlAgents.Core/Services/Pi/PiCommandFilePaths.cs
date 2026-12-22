using System.Text.Json;
using System.Text.RegularExpressions;
using OwlAgents.Core.Services.Agents;

namespace OwlAgents.Core.Services.Pi;

/// <summary>
/// Extrae rutas de fichero de un bash/shell de pi para poder contrastar el contenido
/// antes y despues. owl_agent_file_changes solo veia edit/write nativos, y los agentes
/// que mutan el worktree con bash dejaban el stream <c>files</c> vacio.
/// </summary>
public static class PiCommandFilePaths
{
    public const int MaxPaths = 16;

    private static readonly Regex AssignmentRegex = new(
        """\b([A-Za-z_][A-Za-z0-9_]*)=('(?<sq>[^']*)'|"(?<dq>[^"]*)")""",
        RegexOptions.Compiled);

    private static readonly Regex QuotedRegex = new(
        @"'(?<q>[^']+)'|""(?<q>[^""]+)""",
        RegexOptions.Compiled);

    private static readonly Regex AbsoluteRegex = new(
        """(?i)(?:[A-Za-z]:[\\/]|\\\\)[^\s'"]+""",
        RegexOptions.Compiled);

    private static readonly Regex UnixAbsoluteRegex = new(
        """(?<![A-Za-z0-9_:/])/(?!/)[^\s'";|<>]+""", RegexOptions.Compiled);

    public static bool IsCommandTool(string? name) =>
        name?.Trim().ToLowerInvariant() is "bash" or "shell" or "cmd" or "powershell" or "pwsh";

    public static IReadOnlyList<string> Extract(string? argsJson, string? cwd)
    {
        var command = ReadCommand(argsJson);
        if (string.IsNullOrWhiteSpace(command)) return [];

        var assignments = ReadAssignments(command);
        var tokens = new List<string>();
        foreach (var value in assignments.Values) tokens.Add(value);
        foreach (Match match in QuotedRegex.Matches(command))
        {
            var quoted = match.Groups["q"].Value;
            if (quoted.Length > 0) tokens.Add(quoted);
        }
        if (OperatingSystem.IsWindows())
            foreach (Match match in AbsoluteRegex.Matches(command)) tokens.Add(match.Value);
        if (!OperatingSystem.IsWindows())
            foreach (Match match in UnixAbsoluteRegex.Matches(command)) tokens.Add(match.Value);

        var comparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparison);
        var resolved = new List<string>();
        foreach (var token in tokens)
        {
            var expanded = Expand(token, assignments);
            if (string.IsNullOrWhiteSpace(expanded)) continue;
            if (expanded.StartsWith("https://",StringComparison.OrdinalIgnoreCase) ||
                expanded.StartsWith("http://",StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var full in Resolve(expanded, cwd, assignments))
            {
                if (!IsCandidateFile(full) || !seen.Add(full)) continue;
                resolved.Add(full);
                if (resolved.Count >= MaxPaths) return resolved;
            }
        }

        return resolved;
    }

    private static string? ReadCommand(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;
        var text = argsJson.Trim();
        if (!text.StartsWith('{')) return text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            foreach (var name in new[] { "command", "cmd", "script", "input" })
            {
                if (doc.RootElement.TryGetProperty(name, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    value.GetString() is { Length: > 0 } command)
                    return command;
            }
        }
        catch (JsonException) { /* argumentos no-JSON: se trata el texto entero */ }

        return text;
    }

    private static Dictionary<string, string> ReadAssignments(string command)
    {
        var assignments = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in AssignmentRegex.Matches(command))
        {
            var value = match.Groups["sq"].Success ? match.Groups["sq"].Value : match.Groups["dq"].Value;
            if (value.Length > 0) assignments[match.Groups[1].Value] = value;
        }

        return assignments;
    }

    private static string Expand(string token, Dictionary<string, string> assignments)
    {
        var value = token;
        var names = assignments.Keys.OrderByDescending(name => name.Length).ToList();
        for (var round = 0; round < 4; round++)
        {
            var next = value;
            foreach (var name in names)
            {
                next = next.Replace("${" + name + "}", assignments[name], StringComparison.Ordinal);
                next = next.Replace("$" + name, assignments[name], StringComparison.Ordinal);
            }
            if (next == value) break;
            value = next;
        }

        return value;
    }

    private static IEnumerable<string> Resolve(string token, string? cwd, Dictionary<string, string> assignments)
    {
        if (TryFullPath(token, out var full) && Path.IsPathFullyQualified(token))
        {
            yield return full;
            yield break;
        }

        var yielded = false;
        foreach (var root in AssignmentRoots(assignments))
        {
            if (TryFullPath(Path.Combine(root, token), out var combined))
            {
                yield return combined;
                yielded = true;
            }
        }

        if (string.IsNullOrWhiteSpace(cwd)) yield break;
        if (!TryFullPath(Path.Combine(cwd, token), out var fromCwd)) yield break;
        if (!yielded || File.Exists(fromCwd)) yield return fromCwd;
    }

    private static IEnumerable<string> AssignmentRoots(Dictionary<string, string> assignments)
    {
        foreach (var value in assignments.Values)
        {
            if (!Path.IsPathFullyQualified(value) || !TryFullPath(value, out var full)) continue;
            if (HasFileExtension(full) && !Directory.Exists(full)) continue;
            yield return full;
        }
    }

    private static bool IsCandidateFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.Contains('*', StringComparison.Ordinal) || path.Contains('?', StringComparison.Ordinal)) return false;
        if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            // Solo ficheros regulares (o aun inexistentes que el comando pueda crear): File.Exists
            // tambien acepta /dev/console, FIFOs y sockets, y leerlos bloquea la instantanea.
            return FileSnapshotReader.Probe(path) switch
            {
                SnapshotFileKind.Regular => true,
                SnapshotFileKind.Missing => HasFileExtension(path),
                _ => false
            };
        }
        catch { return false; }
    }

    private static bool HasFileExtension(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Length > 1;
    }

    private static bool TryFullPath(string path, out string full)
    {
        try
        {
            full = Path.GetFullPath(path);
            return full.Length > 0;
        }
        catch
        {
            full = "";
            return false;
        }
    }
}
