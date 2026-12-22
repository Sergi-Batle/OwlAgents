using System.Text;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

/// <summary>Canonicaliza paths y patches para que todos los runtimes publiquen el mismo contrato.</summary>
public static class SessionFileChangeNormalizer
{
    public const int MaxDiffLength = 20_000;

    public static SessionFileChangePayload Normalize(string? path, string? kind, string? diff, string? cwd = null)
        => new()
        {
            Path = NormalizePath(path, cwd),
            Kind = NormalizeKind(kind),
            Diff = Cap(NormalizeLf(diff))
        };

    public static string NormalizePath(string? path, string? cwd = null)
    {
        var value = (path ?? "").Trim();
        if (value.Length == 0) return "(desconocido)";
        var wasUnc = value.StartsWith("\\\\", StringComparison.Ordinal);
        try
        {
            if (!string.IsNullOrWhiteSpace(cwd) && Path.IsPathFullyQualified(value))
            {
                var root = Path.GetFullPath(cwd).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var full = Path.GetFullPath(value);
                var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(full, root, comparison))
                {
                    value = ".";
                    wasUnc = false;
                }
                else if (full.StartsWith(root + Path.DirectorySeparatorChar, comparison))
                {
                    value = Path.GetRelativePath(root, full);
                    wasUnc = false;
                }
            }
        }
        catch { /* los providers pueden emitir rutas no locales */ }
        value = value.Replace('\\', '/');
        while (value.Contains("//", StringComparison.Ordinal)) value = value.Replace("//", "/", StringComparison.Ordinal);
        if (wasUnc && !value.StartsWith("//", StringComparison.Ordinal)) value = "/" + value;
        while (value.StartsWith("./", StringComparison.Ordinal)) value = value[2..];
        return value;
    }

    public static string NormalizeKind(string? kind) => kind?.Trim().ToLowerInvariant() switch
    {
        "add" or "create" or "created" => "add",
        "delete" or "remove" or "removed" => "delete",
        _ => "update"
    };

    public static string CreateUnifiedDiff(string? path, string? oldText, string? newText, string? kind = null)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);
        var safePath = NormalizePath(path);
        var oldName = NormalizeKind(kind) == "add" ? "/dev/null" : "a/" + safePath;
        var newName = NormalizeKind(kind) == "delete" ? "/dev/null" : "b/" + safePath;
        var sb = new StringBuilder().Append("--- ").AppendLine(oldName).Append("+++ ").AppendLine(newName);
        var rows = BuildRows(oldLines, newLines);
        var changed = rows.Select((row, index) => (row, index)).Where(x => x.row.Marker != ' ').Select(x => x.index).ToList();
        if (changed.Count == 0) return Cap(sb.ToString().TrimEnd());

        const int context = 3;
        var hunks = new List<(int Start, int End)>();
        foreach (var index in changed)
        {
            var start = Math.Max(0, index - context);
            var end = Math.Min(rows.Count - 1, index + context);
            if (hunks.Count > 0 && start <= hunks[^1].End + 1)
                hunks[^1] = (hunks[^1].Start, Math.Max(hunks[^1].End, end));
            else
                hunks.Add((start, end));
        }

        foreach (var hunk in hunks)
        {
            var slice = rows.GetRange(hunk.Start, hunk.End - hunk.Start + 1);
            var oldCount = slice.Count(row => row.Marker != '+');
            var newCount = slice.Count(row => row.Marker != '-');
            var oldStart = slice[0].OldBefore + (oldCount == 0 ? 0 : 1);
            var newStart = slice[0].NewBefore + (newCount == 0 ? 0 : 1);
            sb.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
                .Append(" +").Append(newStart).Append(',').Append(newCount).AppendLine(" @@");
            foreach (var row in slice) sb.Append(row.Marker).AppendLine(row.Text);
        }
        return Cap(sb.ToString().TrimEnd());
    }

    public static string NormalizeLf(string? value) => (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n');

    private static string[] SplitLines(string? value)
    {
        var normalized = NormalizeLf(value);
        if (normalized.Length == 0) return [];
        var lines = normalized.Split('\n');
        return normalized.EndsWith('\n') ? lines[..^1] : lines;
    }

    private static List<DiffRow> BuildRows(IReadOnlyList<string> oldLines, IReadOnlyList<string> newLines)
    {
        // Evita una matriz enorme para ficheros atípicos: conserva prefijo/sufijo común y trata
        // el centro como reemplazo. El resultado sigue siendo un diff válido y acotable.
        if ((long)(oldLines.Count + 1) * (newLines.Count + 1) > 4_000_000)
            return BuildLargeRows(oldLines, newLines);

        var lcs = new int[oldLines.Count + 1, newLines.Count + 1];
        for (var i = oldLines.Count - 1; i >= 0; i--)
            for (var j = newLines.Count - 1; j >= 0; j--)
                lcs[i, j] = oldLines[i] == newLines[j]
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);

        var result = new List<DiffRow>();
        var oldIndex = 0;
        var newIndex = 0;
        while (oldIndex < oldLines.Count || newIndex < newLines.Count)
        {
            if (oldIndex < oldLines.Count && newIndex < newLines.Count && oldLines[oldIndex] == newLines[newIndex])
            {
                result.Add(new DiffRow(' ', oldLines[oldIndex], oldIndex++, newIndex++));
            }
            else if (newIndex < newLines.Count &&
                     (oldIndex == oldLines.Count || lcs[oldIndex, newIndex + 1] > lcs[oldIndex + 1, newIndex]))
            {
                result.Add(new DiffRow('+', newLines[newIndex], oldIndex, newIndex++));
            }
            else
            {
                result.Add(new DiffRow('-', oldLines[oldIndex], oldIndex++, newIndex));
            }
        }
        return result;
    }

    private static List<DiffRow> BuildLargeRows(IReadOnlyList<string> oldLines, IReadOnlyList<string> newLines)
    {
        var prefix = 0;
        while (prefix < oldLines.Count && prefix < newLines.Count && oldLines[prefix] == newLines[prefix]) prefix++;
        var suffix = 0;
        while (suffix < oldLines.Count - prefix && suffix < newLines.Count - prefix &&
               oldLines[oldLines.Count - 1 - suffix] == newLines[newLines.Count - 1 - suffix]) suffix++;

        var result = new List<DiffRow>(oldLines.Count + newLines.Count);
        for (var i = 0; i < prefix; i++) result.Add(new DiffRow(' ', oldLines[i], i, i));
        var oldIndex = prefix;
        var newIndex = prefix;
        while (oldIndex < oldLines.Count - suffix)
            result.Add(new DiffRow('-', oldLines[oldIndex], oldIndex++, newIndex));
        while (newIndex < newLines.Count - suffix)
            result.Add(new DiffRow('+', newLines[newIndex], oldIndex, newIndex++));
        for (var i = 0; i < suffix; i++)
            result.Add(new DiffRow(' ', oldLines[oldIndex], oldIndex++, newIndex++));
        return result;
    }

    private sealed record DiffRow(char Marker, string Text, int OldBefore, int NewBefore);

    private static string Cap(string value) => value.Length <= MaxDiffLength ? value : value[..MaxDiffLength] + "\n… (truncado)";
}
