namespace OwlAgents.Core.Services.Agents.Todos;

/// <summary>
/// Localiza el JSONL de una sesion pi sin recorrer el arbol de todas las sesiones.
/// Solo acepta un fichero bajo la raiz gestionada o la raiz nativa.
/// </summary>
public static class PiTodoJsonlLocator
{
    public const long MaxBytes = 8_000_000;

    public static string? Find(string? piSessionRoot, string internalSessionId, string? externalSessionId,
        string? nativeRoot = null)
    {
        var roots = AllowedRoots(piSessionRoot, nativeRoot);
        if (roots.Count == 0 || string.IsNullOrWhiteSpace(internalSessionId)) return null;

        var managed = Path.Combine(DefaultRoot(piSessionRoot), internalSessionId.Trim());
        var fromManaged = NewestJsonl(managed);
        if (fromManaged is not null) return fromManaged;

        if (!string.IsNullOrWhiteSpace(externalSessionId))
        {
            var external = externalSessionId.Trim();
            if (IsUnderRoots(external, roots, out var full))
            {
                if (File.Exists(full) && full.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
                    return full;
                var fromDir = NewestJsonl(full);
                if (fromDir is not null) return fromDir;
            }

            if (SafeId(external))
            {
                foreach (var root in roots)
                {
                    var file = Path.Combine(root, external + ".jsonl");
                    if (File.Exists(file)) return file;
                    var nested = NewestJsonl(Path.Combine(root, external));
                    if (nested is not null) return nested;
                }
            }
        }
        return null;
    }

    public static IReadOnlyList<string> ReadLines(string path)
    {
        var lines = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines;
    }

    public static string DefaultRoot(string? piSessionRoot)
        => string.IsNullOrWhiteSpace(piSessionRoot)
            ? OwlAgents.BaseTypes.Options.AgentRuntimePaths.PiSessionRoot()
            : piSessionRoot;

    public static string DefaultNativeRoot()
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".pi", "agent", "sessions");

    private static List<string> AllowedRoots(string? piSessionRoot, string? nativeRoot)
    {
        var roots = new List<string>();
        AddRoot(roots, DefaultRoot(piSessionRoot));
        AddRoot(roots, string.IsNullOrWhiteSpace(nativeRoot) ? DefaultNativeRoot() : nativeRoot);
        return roots;
    }

    private static void AddRoot(List<string> roots, string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (!roots.Contains(full, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
                roots.Add(full);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
    }

    private static string? NewestJsonl(string directory)
    {
        if (!Directory.Exists(directory)) return null;
        string? best = null;
        var bestTime = DateTime.MinValue;
        foreach (var file in Directory.EnumerateFiles(directory, "*.jsonl", SearchOption.TopDirectoryOnly))
        {
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(file); }
            catch (IOException) { continue; }
            if (best is null || written > bestTime)
            {
                best = file;
                bestTime = written;
            }
        }
        return best;
    }

    private static bool IsUnderRoots(string candidate, IReadOnlyList<string> roots, out string full)
    {
        full = "";
        try { full = Path.GetFullPath(candidate); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        foreach (var root in roots)
        {
            var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                         + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (full.Equals(root, comparison) || full.StartsWith(prefix, comparison))
                return true;
        }
        return false;
    }

    private static bool SafeId(string value)
        => value.Length is > 0 and <= 80
           && value.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) < 0;
}
