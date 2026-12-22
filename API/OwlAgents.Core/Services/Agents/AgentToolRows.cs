namespace OwlAgents.Core.Services.Agents;

// Vocabulario comun de filas de herramienta para todos los proveedores.
//
// El desktop elige el verbo del desplegable por Stream (command -> "Ejecutado", search -> "Buscado",
// tool -> "Usado") y detecta el fallo leyendo la ULTIMA linea de Detail (`exit {n}` con n != 0 o
// `estado: failed|declined`), que es lo que ya emitia Codex. Sin columna extra en la tabla.
public static class AgentToolRows
{
    public const string Command = "command";
    public const string Search = "search";
    public const string Tool = "tool";

    // Nombres ya normalizados (sin _ ni -, minusculas).
    private static readonly HashSet<string> CommandNames = new(StringComparer.Ordinal)
    {
        "bash", "bashoutput", "shell", "sh", "pwsh", "powershell", "terminal", "exec", "execute",
        "run", "runcommand", "runterminalcmd", "killshell", "command", "commandexecution"
    };

    private static readonly HashSet<string> SearchNames = new(StringComparer.Ordinal)
    {
        "grep", "glob", "search", "find", "websearch", "webfetch", "fetch"
    };

    // Clasifica el stream de una herramienta por su nombre. Los MCP (mcp__server__tool) son 'tool'.
    public static string StreamFor(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return Tool;
        var name = toolName.Trim().ToLowerInvariant();
        if (name.StartsWith("mcp__", StringComparison.Ordinal)) return Tool;
        name = name.Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (CommandNames.Contains(name)) return Command;
        return SearchNames.Contains(name) ? Search : Tool;
    }

    // Cierra el Detail de una fila final con el marcador de estado que lee el desktop.
    public static string? WithStatus(string? detail, bool succeeded, string failedStatus = "failed")
    {
        var body = Cap(detail)?.TrimEnd();
        if (succeeded) return string.IsNullOrWhiteSpace(body) ? null : body;
        return string.IsNullOrWhiteSpace(body)
            ? $"estado: {failedStatus}"
            : $"{body}\nestado: {failedStatus}";
    }

    // Trunca el cuerpo (stdout/resultado) antes de persistirlo; el marcador de estado va despues.
    public static string? Cap(string? detail, int max = 4000)
    {
        if (string.IsNullOrWhiteSpace(detail)) return null;
        return detail.Length <= max ? detail : detail[..max] + "\n… (truncado)";
    }

    // Titulo de una linea: sin saltos y acotado, que es lo que cabe en la cabecera del desplegable.
    public static string SingleLine(string? value, int max = 160)
    {
        if (string.IsNullOrWhiteSpace(value)) return "herramienta";
        var line = value.Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal).Trim();
        return line.Length <= max ? line : line[..max] + "…";
    }
}
