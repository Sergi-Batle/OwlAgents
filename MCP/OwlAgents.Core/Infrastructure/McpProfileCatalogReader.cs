using OwlAgents.Core.Models;
using System.Globalization;
using YamlDotNet.Serialization;

namespace OwlAgents.Core.Infrastructure;

/// <summary>
/// Lee y valida <c>mcp_profiles/profiles.yaml</c>. El YAML se deserializa a mapas sueltos a
/// proposito: los bloques <c>mcpJson</c>, <c>codex</c> y <c>grok</c> son extras de cada cliente y
/// tienen que poder crecer sin tocar C#.
/// </summary>
public static class McpProfileCatalogReader
{
    public static McpProfileCatalog Read(string catalogPath)
    {
        var path = Path.GetFullPath(catalogPath);
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                $"MCP profile catalog not found at '{path}'. Set {Configuration.McpProfileOptions.PathVariable} or create the file.");
        }

        // La raiz del catalogo es la carpeta que contiene mcp_profiles: contra ella se resuelven las
        // rutas relativas de los DLL.
        var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, ".."));

        var deserializer = new DeserializerBuilder()
            .WithAttemptingUnquotedStringTypeDeserialization()
            .Build();
        var document = deserializer.Deserialize<object?>(File.ReadAllText(path));
        var map = AsMap(document, "root");

        var version = map.TryGetValue("version", out var rawVersion)
            ? Convert.ToInt32(rawVersion, CultureInfo.InvariantCulture)
            : 1;
        if (version != 1)
        {
            throw new InvalidOperationException($"Unsupported MCP profile catalog version {version}. Expected 1.");
        }

        var projects = ReadProjects(map);
        var servers = ReadServers(map, root);
        var profiles = ReadProfiles(map, projects, servers);

        return new McpProfileCatalog(path, root, version, servers, profiles);
    }

    private static Dictionary<string, string> ReadProjects(IReadOnlyDictionary<string, object?> map)
    {
        var projects = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Section(map, "projects"))
        {
            var project = AsMap(value, $"projects.{name}");
            if (!project.TryGetValue("path", out var rawPath) || rawPath is not string text ||
                string.IsNullOrWhiteSpace(text))
            {
                throw new InvalidOperationException($"Project '{name}' has no path.");
            }

            projects[name] = Path.GetFullPath(text.Trim());
        }

        if (projects.Count == 0)
        {
            throw new InvalidOperationException("The MCP profile catalog declares no projects.");
        }

        return projects;
    }

    private static Dictionary<string, McpServerDefinition> ReadServers(
        IReadOnlyDictionary<string, object?> map,
        string root)
    {
        var servers = new Dictionary<string, McpServerDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in Section(map, "servers"))
        {
            var server = AsMap(value, $"servers.{name}");
            var transport = server.TryGetValue("transport", out var rawTransport) && rawTransport is string text
                ? text.Trim().ToLowerInvariant()
                : McpServerDefinition.StdioTransport;
            if (transport is not (McpServerDefinition.StdioTransport or McpServerDefinition.HttpTransport))
            {
                throw new InvalidOperationException(
                    $"Server '{name}' has transport '{transport}'. Expected stdio or http.");
            }

            var command = Text(server, "command");
            var url = Text(server, "url");
            var args = Strings(server, "args", $"servers.{name}.args");

            // `dll` es azucar para el caso comun: un servidor .NET que se lanza con dotnet y una
            // ruta relativa a la raiz del catalogo.
            if (Text(server, "dll") is { } dll)
            {
                var resolved = Path.GetFullPath(Path.Combine(root, dll.Replace('/', Path.DirectorySeparatorChar)));
                args = [resolved, .. args];
                command ??= "dotnet";
            }

            if (transport == McpServerDefinition.StdioTransport && string.IsNullOrWhiteSpace(command))
            {
                throw new InvalidOperationException($"Server '{name}' is stdio and has no command or dll.");
            }

            if (transport == McpServerDefinition.HttpTransport && string.IsNullOrWhiteSpace(url))
            {
                throw new InvalidOperationException($"Server '{name}' is http and has no url.");
            }

            servers[name] = new McpServerDefinition(
                name,
                transport,
                command,
                args,
                url,
                Environment(server, $"servers.{name}.env"),
                Extras(server, "mcpJson", $"servers.{name}.mcpJson"),
                Extras(server, "codex", $"servers.{name}.codex"),
                Extras(server, "grok", $"servers.{name}.grok"));
        }

        if (servers.Count == 0)
        {
            throw new InvalidOperationException("The MCP profile catalog declares no servers.");
        }

        return servers;
    }

    private static List<McpProfile> ReadProfiles(
        IReadOnlyDictionary<string, object?> map,
        IReadOnlyDictionary<string, string> projects,
        IReadOnlyDictionary<string, McpServerDefinition> servers)
    {
        var profiles = new List<McpProfile>();
        foreach (var (name, value) in Section(map, "profiles"))
        {
            var profile = AsMap(value, $"profiles.{name}");
            var project = Text(profile, "project")
                ?? throw new InvalidOperationException($"Profile '{name}' has no project.");
            if (!projects.TryGetValue(project, out var projectPath))
            {
                throw new InvalidOperationException(
                    $"Profile '{name}' points at unknown project '{project}'.");
            }

            var clients = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (client, rawList) in Section(profile, "clients"))
            {
                if (!McpProfileClients.All.Contains(client, StringComparer.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"Profile '{name}' declares unknown client '{client}'. Expected {string.Join(", ", McpProfileClients.All)}.");
                }

                var list = AsList(rawList, $"profiles.{name}.clients.{client}");
                foreach (var server in list)
                {
                    if (!servers.ContainsKey(server))
                    {
                        throw new InvalidOperationException(
                            $"Profile '{name}' assigns unknown server '{server}' to {client}.");
                    }
                }

                clients[client.ToLowerInvariant()] = list;
            }

            // claude y pi comparten .mcp.json: pi carga el fichero entero y claude se acota luego con
            // enabledMcpjsonServers. Un servidor de claude que no este en pi no tendria donde vivir.
            if (clients.TryGetValue(McpProfileClients.Claude, out var claude) &&
                clients.TryGetValue(McpProfileClients.Pi, out var pi))
            {
                var missing = claude.Where(server => !pi.Contains(server, StringComparer.OrdinalIgnoreCase)).ToList();
                if (missing.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Profile '{name}': claude servers must be a subset of pi (both share .mcp.json). Missing from pi: {string.Join(", ", missing)}.");
                }
            }

            profiles.Add(new McpProfile(
                name,
                project,
                projectPath,
                Text(profile, "description") ?? "",
                clients));
        }

        if (profiles.Count == 0)
        {
            throw new InvalidOperationException("The MCP profile catalog declares no profiles.");
        }

        return profiles;
    }

    private static IEnumerable<(string Key, object? Value)> Section(
        IReadOnlyDictionary<string, object?> map,
        string name)
    {
        if (!map.TryGetValue(name, out var value) || value is null)
        {
            yield break;
        }

        foreach (var (key, entry) in AsMap(value, name))
        {
            yield return (key, entry);
        }
    }

    private static IReadOnlyDictionary<string, object?> Extras(
        IReadOnlyDictionary<string, object?> map,
        string name,
        string path)
    {
        if (!map.TryGetValue(name, out var value) || value is null)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        return AsMap(value, path);
    }

    private static IReadOnlyDictionary<string, string> Environment(
        IReadOnlyDictionary<string, object?> map,
        string path)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!map.TryGetValue("env", out var value) || value is null)
        {
            return environment;
        }

        foreach (var (key, entry) in AsMap(value, path))
        {
            environment[key] = entry switch
            {
                null => "",
                string text => text,
                _ => Convert.ToString(entry, CultureInfo.InvariantCulture) ?? ""
            };
        }

        return environment;
    }

    private static string? Text(IReadOnlyDictionary<string, object?> map, string key) =>
        map.TryGetValue(key, out var value) && value is string text && !string.IsNullOrWhiteSpace(text)
            ? text.Trim()
            : null;

    private static IReadOnlyList<string> Strings(
        IReadOnlyDictionary<string, object?> map,
        string key,
        string path) =>
        map.TryGetValue(key, out var value) && value is not null ? AsList(value, path) : [];

    private static Dictionary<string, object?> AsMap(object? value, string path)
    {
        if (value is not IDictionary<object, object> raw)
        {
            throw new InvalidOperationException($"'{path}' must be a mapping in the MCP profile catalog.");
        }

        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var entry in raw)
        {
            map[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? ""] = entry.Value;
        }

        return map;
    }

    private static List<string> AsList(object? value, string path)
    {
        if (value is not IEnumerable<object> raw || value is string)
        {
            throw new InvalidOperationException($"'{path}' must be a list in the MCP profile catalog.");
        }

        return [.. raw.Select(entry => Convert.ToString(entry, CultureInfo.InvariantCulture) ?? "")];
    }
}
