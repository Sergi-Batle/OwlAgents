using OwlAgents.Core.Models;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OwlAgents.Core.Infrastructure;

/// <summary>Contenido que un cliente deberia tener en disco para un perfil.</summary>
public sealed record McpProfilePlanFile(string Client, string Path, string Content);

/// <summary>
/// Traduce un perfil al fichero de cada cliente. Cada renderizador recibe el texto que hay hoy en
/// disco y devuelve el que deberia haber: asi el mismo codigo sirve para el status (comparar) y para
/// el apply (escribir), y lo que no gestionamos sobrevive intacto.
/// </summary>
public static partial class McpProfileWriters
{
    private const string GeneratedMarker = "owl_mcp_profile_apply";

    [GeneratedRegex(@"(?m)^\s*\[mcp_servers\.(?<name>[^.\]]+)", RegexOptions.CultureInvariant)]
    private static partial Regex TomlServerHeaderRegex();

    /// <summary>
    /// Nombres de servidor declarados en un config TOML. Se usa contra el config de USUARIO de codex
    /// y grok: lo que el usuario tiene ahi se carga tambien en el proyecto, asi que lo que el perfil
    /// no incluya hay que apagarlo explicitamente con enabled = false.
    /// </summary>
    public static IReadOnlyList<string> ReadTomlServerNames(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var names = new List<string>();
        foreach (Match match in TomlServerHeaderRegex().Matches(File.ReadAllText(path)))
        {
            var name = match.Groups["name"].Value.Trim().Trim('"', '\'');
            if (name.Length > 0 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }

        return names;
    }

    /// <summary>
    /// <c>.mcp.json</c>: lo leen claude y pi. pi no tiene seleccion propia, asi que el fichero
    /// contiene exactamente los servidores del perfil para pi; claude se acota despues en
    /// settings.local.json.
    /// </summary>
    public static string RenderMcpJson(string? existing, IReadOnlyList<McpServerDefinition> servers)
    {
        var root = Parse(existing) as JsonObject ?? [];
        var previous = root["mcpServers"] as JsonObject;
        var mcpServers = new JsonObject();

        foreach (var server in servers)
        {
            // Se parte de la entrada que ya hubiera para conservar claves que no gestionamos
            // (searchKeywords, campos propios de un cliente), como hace Update-McpJson.ps1.
            var entry = previous?[server.Name]?.DeepClone() as JsonObject ?? [];
            if (server.Transport == McpServerDefinition.HttpTransport)
            {
                entry.Remove("command");
                entry.Remove("args");
                entry["type"] = "http";
                entry["url"] = server.Url;
            }
            else
            {
                entry.Remove("url");
                entry["type"] = "stdio";
                entry["command"] = server.Command;
                entry["args"] = new JsonArray([.. server.Args.Select(argument => (JsonNode)JsonValue.Create(argument)!)]);
            }

            if (server.Env.Count > 0)
            {
                var environment = new JsonObject();
                foreach (var (key, value) in server.Env)
                {
                    environment[key] = value;
                }

                entry["env"] = environment;
            }

            foreach (var (key, value) in server.McpJson)
            {
                entry[key] = ToJson(value);
            }

            mcpServers[server.Name] = entry;
        }

        root["mcpServers"] = mcpServers;
        return Json(root, existing);
    }

    /// <summary>
    /// <c>.claude\settings.local.json</c>: la seleccion de claude dentro del <c>.mcp.json</c>
    /// compartido. Solo se tocan las tres claves de MCP; permisos y todo lo demas se conservan.
    /// </summary>
    public static string RenderClaudeSettings(
        string? existing,
        IReadOnlyList<string> claudeServers,
        IReadOnlyList<string> fileServers)
    {
        var root = Parse(existing) as JsonObject ?? [];
        root["enabledMcpjsonServers"] = new JsonArray(
            [.. claudeServers.Select(name => (JsonNode)JsonValue.Create(name)!)]);
        root["disabledMcpjsonServers"] = new JsonArray([.. fileServers
            .Where(name => !claudeServers.Contains(name, StringComparer.OrdinalIgnoreCase))
            .Select(name => (JsonNode)JsonValue.Create(name)!)]);

        // Con enableAllProjectMcpServers en true claude ignora la lista y arranca todo el .mcp.json,
        // que es justo lo que el perfil quiere poder acotar.
        root["enableAllProjectMcpServers"] = false;
        return Json(root, existing);
    }

    /// <summary>
    /// <c>.codex\config.toml</c> o <c>.grok\config.toml</c>: se regeneran los bloques
    /// <c>[mcp_servers.*]</c> y se conserva el resto del fichero (por ejemplo <c>[plugins]</c>).
    /// En grok, el <c>[plugins]</c> de proyecto pisa el de usuario: un bloque vacio reactivaria
    /// context-mode, asi que el apply siempre deja <c>disabled = ["context-mode"]</c>.
    /// </summary>
    /// <param name="disabledServers">
    /// Servidores del catalogo que el perfil no quiere: se escriben enteros y con
    /// <c>enabled = false</c>. Grok ignora una entrada de proyecto que solo lleve la bandera y sigue
    /// arrancando el servidor de usuario, asi que la definicion completa no es adorno.
    /// </param>
    /// <param name="disabledUnknownServers">
    /// Nombres que solo existen en el config de usuario y no estan en el catalogo: no hay definicion
    /// que copiar, asi que se apagan solo con la bandera. Codex lo respeta; grok, no.
    /// </param>
    public static string RenderToml(
        string? existing,
        string client,
        string profileName,
        string catalogPath,
        IReadOnlyList<McpServerDefinition> servers,
        IReadOnlyList<McpServerDefinition> disabledServers,
        IReadOnlyList<string> disabledUnknownServers)
    {
        var newline = Newline(existing);
        var preserved = StripGeneratedHeader(RemoveServerSections(existing ?? "", newline), newline);
        if (client == McpProfileClients.Grok)
        {
            preserved = EnsureGrokContextModeDisabled(preserved, newline);
        }

        var text = new StringBuilder();
        text.Append($"# Generado por owl_mcp_profile_apply (perfil: {profileName}, cliente: {client}).{newline}");
        text.Append($"# Fuente: {catalogPath}{newline}");
        text.Append($"# Editar el catalogo, no este fichero: el siguiente apply lo reescribe.{newline}");
        text.Append(newline);

        if (preserved.Length > 0)
        {
            text.Append(preserved.TrimEnd('\r', '\n'));
            text.Append(newline);
            text.Append(newline);
        }

        foreach (var server in servers)
        {
            AppendServer(text, newline, client, server, enabled: true);
        }

        // Lo que el config de usuario declara y el perfil no quiere: sin este bloque seguiria
        // cargandose, porque el fichero de proyecto solo anade.
        foreach (var server in disabledServers)
        {
            AppendServer(text, newline, client, server, enabled: false);
        }

        foreach (var name in disabledUnknownServers)
        {
            text.Append($"[mcp_servers.{name}]{newline}");
            text.Append($"enabled = false{newline}");
            text.Append(newline);
        }

        return text.ToString().TrimEnd('\r', '\n') + newline;
    }

    private static void AppendServer(
        StringBuilder text,
        string newline,
        string client,
        McpServerDefinition server,
        bool enabled)
    {
        text.Append($"[mcp_servers.{server.Name}]{newline}");
        if (server.Transport == McpServerDefinition.HttpTransport)
        {
            text.Append($"url = {TomlValue(server.Url)}{newline}");
        }
        else
        {
            text.Append($"command = {TomlValue(server.Command)}{newline}");
            text.Append($"args = {TomlValue(server.Args)}{newline}");
        }

        var extras = client == McpProfileClients.Codex ? server.Codex : server.Grok;
        foreach (var (key, value) in extras)
        {
            text.Append($"{key} = {TomlValue(value)}{newline}");
        }

        text.Append($"enabled = {(enabled ? "true" : "false")}{newline}");
        text.Append(newline);

        if (enabled && server.Env.Count > 0)
        {
            text.Append($"[mcp_servers.{server.Name}.env]{newline}");
            foreach (var (key, value) in server.Env)
            {
                text.Append($"{key} = {TomlValue(value)}{newline}");
            }

            text.Append(newline);
        }
    }

    /// <summary>
    /// Grok: el <c>[plugins]</c> de <c>.grok/config.toml</c> sustituye al de usuario.
    /// Un bloque vacio reactiva context-mode; esta pasada deja el plugin en <c>disabled</c>.
    /// </summary>
    private static string EnsureGrokContextModeDisabled(string preserved, string newline)
    {
        const string header = "[plugins]";
        const string disabledLine = "disabled = [\"context-mode\"]";
        const string plugin = "context-mode";

        if (string.IsNullOrWhiteSpace(preserved))
        {
            return header + newline + disabledLine;
        }

        var lines = preserved.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .ToList();
        var pluginsIndex = lines.FindIndex(line => line.Trim() == header);
        if (pluginsIndex < 0)
        {
            return header + newline + disabledLine + newline + newline + preserved.TrimStart('\r', '\n');
        }

        var sectionEnd = pluginsIndex + 1;
        while (sectionEnd < lines.Count)
        {
            var trimmed = lines[sectionEnd].TrimStart();
            if (trimmed.StartsWith('[') && trimmed.Contains(']'))
            {
                break;
            }

            sectionEnd++;
        }

        var disabledIdx = -1;
        for (var i = pluginsIndex + 1; i < sectionEnd; i++)
        {
            if (lines[i].TrimStart().StartsWith("disabled", StringComparison.OrdinalIgnoreCase))
            {
                disabledIdx = i;
                break;
            }
        }

        if (disabledIdx >= 0)
        {
            if (!lines[disabledIdx].Contains(plugin, StringComparison.OrdinalIgnoreCase))
            {
                lines[disabledIdx] = AddToTomlStringArray(lines[disabledIdx], plugin);
            }
        }
        else
        {
            lines.Insert(pluginsIndex + 1, disabledLine);
        }

        return string.Join(newline, lines).TrimEnd('\r', '\n');
    }

    private static string AddToTomlStringArray(string line, string item)
    {
        var trimmed = line.Trim();
        var eq = trimmed.IndexOf('=');
        if (eq < 0)
        {
            return $"disabled = [\"{item}\"]";
        }

        var rhs = trimmed[(eq + 1)..].Trim();
        if (!rhs.StartsWith('[') || !rhs.EndsWith(']'))
        {
            return $"disabled = [\"{item}\"]";
        }

        var inner = rhs[1..^1].Trim();
        if (inner.Length == 0)
        {
            return $"disabled = [\"{item}\"]";
        }

        if (inner.Contains($"\"{item}\"", StringComparison.Ordinal) ||
            inner.Contains($"'{item}'", StringComparison.Ordinal))
        {
            return line.TrimEnd('\r');
        }

        return $"disabled = [{inner}, \"{item}\"]";
    }

    /// <summary>Quita los bloques <c>[mcp_servers.*]</c>, incluidas sus subtablas <c>.env</c>.</summary>
    private static string RemoveServerSections(string text, string newline)
    {
        var kept = new StringBuilder();
        var skipping = false;
        foreach (var line in text.Split('\n'))
        {
            var content = line.TrimEnd('\r');
            var trimmed = content.TrimStart();
            if (trimmed.StartsWith('['))
            {
                skipping = trimmed.StartsWith("[mcp_servers.", StringComparison.OrdinalIgnoreCase);
            }

            if (!skipping)
            {
                kept.Append(content);
                kept.Append(newline);
            }
        }

        return kept.ToString();
    }

    /// <summary>
    /// Quita la cabecera que dejo el apply anterior para no acumular una por pasada. Solo se come el
    /// bloque de comentarios que empieza con la marca: los comentarios propios del fichero, que van
    /// detras de una linea en blanco, se conservan (si no, cada pasada borraria dos lineas y el apply
    /// nunca seria idempotente).
    /// </summary>
    private static string StripGeneratedHeader(string text, string newline)
    {
        var lines = text.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        var index = 0;
        while (index < lines.Count && lines[index].Trim().Length == 0)
        {
            index++;
        }

        if (index >= lines.Count || !lines[index].Contains(GeneratedMarker, StringComparison.Ordinal))
        {
            return text.Trim('\r', '\n').Length == 0 ? "" : text;
        }

        while (index < lines.Count && lines[index].TrimStart().StartsWith('#'))
        {
            index++;
        }

        var rest = string.Join(newline, lines.Skip(index));
        return rest.Trim('\r', '\n').Length == 0 ? "" : rest.TrimStart('\r', '\n');
    }

    private static string TomlValue(object? value) => value switch
    {
        null => "\"\"",
        bool flag => flag ? "true" : "false",
        string text => TomlString(text),
        IReadOnlyList<string> list => "[" + string.Join(", ", list.Select(TomlString)) + "]",
        IEnumerable<object?> list => "[" + string.Join(", ", list.Select(TomlValue)) + "]",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "\"\""
    };

    // Las rutas de Windows llevan barra invertida: en una cadena basica de TOML habria que
    // escaparla, asi que se usa la literal entre comillas simples salvo que el texto ya lleve una.
    private static string TomlString(string text) =>
        text.Contains('\\') && !text.Contains('\'')
            ? $"'{text}'"
            : "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static JsonNode? ToJson(object? value) => value switch
    {
        null => null,
        bool flag => JsonValue.Create(flag),
        string text => JsonValue.Create(text),
        int number => JsonValue.Create(number),
        long number => JsonValue.Create(number),
        double number => JsonValue.Create(number),
        IEnumerable<object?> list => new JsonArray([.. list.Select(ToJson)]),
        IDictionary<object, object> map => Map(map),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
    };

    private static JsonObject Map(IDictionary<object, object> map)
    {
        var json = new JsonObject();
        foreach (var entry in map)
        {
            json[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = ToJson(entry.Value);
        }

        return json;
    }

    private static JsonNode? Parse(string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(existing);
        }
        catch (JsonException)
        {
            // Un JSON roto no puede frenar el apply: se regenera desde cero y el diff lo cuenta.
            return null;
        }
    }

    private static string Json(JsonNode root, string? existing)
    {
        // El escritor de System.Text.Json sangra con el fin de linea del sistema, asi que primero se
        // normaliza a \n y despues se pone el del fichero.
        var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        var newline = Newline(existing);
        return newline == "\n" ? text + "\n" : text.Replace("\n", "\r\n", StringComparison.Ordinal) + "\r\n";
    }

    /// <summary>Se conserva el fin de linea del fichero para no ensuciar el diff de git.</summary>
    private static string Newline(string? existing) =>
        existing is not null && existing.Contains('\n') && !existing.Contains("\r\n", StringComparison.Ordinal)
            ? "\n"
            : "\r\n";
}
