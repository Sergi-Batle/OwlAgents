using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using System.Text;

namespace OwlAgents.Core.Services;

/// <summary>
/// Perfiles de MCP por proyecto y CLI: leer el catalogo, comparar con el disco y aplicarlo.
/// </summary>
/// <remarks>
/// Es el unico servicio de OwlAgents que no habla con OwlAgents.Api. La configuracion de los
/// clientes son ficheros en la maquina donde corre este servidor, asi que pasar por HTTP solo
/// anadiria un salto. El alcance de escritura es siempre nivel proyecto: la configuracion de usuario
/// (~/.codex, ~/.grok, ~/.claude.json) se lee, nunca se toca.
/// </remarks>
public sealed class McpProfileService(McpProfileOptions options)
{
    private const string Unchanged = "unchanged";
    private const string Pending = "pending";
    private const string Create = "create";
    private const string Update = "update";

    public McpProfileListResult List()
    {
        var catalog = McpProfileCatalogReader.Read(options.CatalogPath);
        var profiles = catalog.Profiles
            .Select(profile => new McpProfileSummary(
                profile.Name,
                profile.Project,
                profile.ProjectPath,
                profile.Description,
                [.. ClientsOf(profile).Select(client => new McpProfileClientPlan(
                    client,
                    profile.Clients[client],
                    profile.Clients[client].Count))]))
            .ToList();

        return new McpProfileListResult(
            catalog.CatalogPath,
            profiles,
            [.. catalog.Servers.Keys.Order(StringComparer.Ordinal)],
            profiles.Count);
    }

    public McpProfileStatusResult Status(string profileName, IReadOnlyList<string>? clients = null)
    {
        var catalog = McpProfileCatalogReader.Read(options.CatalogPath);
        var profile = Find(catalog, profileName);
        var scope = Scope(profile, clients);
        var files = Plan(catalog, profile, scope)
            .Select(file =>
            {
                var current = Read(file.Path);
                return current == file.Content
                    ? new McpProfileFileChange(file.Client, file.Path, Unchanged, "coincide con el perfil")
                    : new McpProfileFileChange(file.Client, file.Path, Pending, Detail(current, file.Content));
            })
            .ToList();

        var pending = files.Count(file => file.Action != Unchanged);
        return new McpProfileStatusResult(
            profile.Name,
            profile.Project,
            profile.ProjectPath,
            catalog.CatalogPath,
            pending == 0,
            files,
            pending);
    }

    public McpProfileApplyResult Apply(
        string profileName,
        IReadOnlyList<string>? clients = null,
        bool dryRun = false)
    {
        var catalog = McpProfileCatalogReader.Read(options.CatalogPath);
        var profile = Find(catalog, profileName);
        var scope = Scope(profile, clients);
        var files = new List<McpProfileFileChange>();

        foreach (var file in Plan(catalog, profile, scope))
        {
            var current = Read(file.Path);
            if (current == file.Content)
            {
                files.Add(new McpProfileFileChange(file.Client, file.Path, Unchanged, "coincide con el perfil"));
                continue;
            }

            var action = current is null ? Create : Update;
            var detail = Detail(current, file.Content);
            if (dryRun)
            {
                files.Add(new McpProfileFileChange(file.Client, file.Path, Pending, $"{action}: {detail}"));
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(file.Path)!);
            File.WriteAllText(file.Path, file.Content, new UTF8Encoding(false));
            files.Add(new McpProfileFileChange(file.Client, file.Path, action, detail));
        }

        return new McpProfileApplyResult(
            profile.Name,
            profile.Project,
            profile.ProjectPath,
            catalog.CatalogPath,
            dryRun,
            scope,
            files,
            files.Count(file => file.Action is Create or Update),
            files.Count(file => file.Action == Unchanged));
    }

    /// <summary>Que fichero deberia tener cada cliente para este perfil.</summary>
    private IReadOnlyList<McpProfilePlanFile> Plan(
        McpProfileCatalog catalog,
        McpProfile profile,
        IReadOnlyList<string> scope)
    {
        var files = new List<McpProfilePlanFile>();
        var wantsPi = scope.Contains(McpProfileClients.Pi);
        var wantsClaude = scope.Contains(McpProfileClients.Claude);

        if (wantsPi || wantsClaude)
        {
            // pi carga el .mcp.json entero, asi que su lista manda sobre el contenido del fichero.
            // Sin pi en el perfil, el fichero lo define claude y el subconjunto es el total.
            var owner = profile.Clients.TryGetValue(McpProfileClients.Pi, out var pi)
                ? pi
                : profile.Clients.GetValueOrDefault(McpProfileClients.Claude, []);
            var label = wantsPi && wantsClaude ? "claude+pi" : wantsPi ? McpProfileClients.Pi : McpProfileClients.Claude;
            var path = Path.Combine(profile.ProjectPath, ".mcp.json");
            files.Add(new McpProfilePlanFile(
                label,
                path,
                McpProfileWriters.RenderMcpJson(Read(path), Definitions(catalog, owner))));

            if (wantsClaude)
            {
                var settings = Path.Combine(profile.ProjectPath, ".claude", "settings.local.json");
                files.Add(new McpProfilePlanFile(
                    McpProfileClients.Claude,
                    settings,
                    McpProfileWriters.RenderClaudeSettings(
                        Read(settings),
                        profile.Clients.GetValueOrDefault(McpProfileClients.Claude, []),
                        owner)));
            }
        }

        foreach (var client in new[] { McpProfileClients.Codex, McpProfileClients.Grok })
        {
            if (!scope.Contains(client))
            {
                continue;
            }

            var wanted = profile.Clients.GetValueOrDefault(client, []);
            var userConfig = client == McpProfileClients.Codex
                ? options.CodexUserConfigPath
                : options.GrokUserConfigPath;
            var inherited = McpProfileWriters.ReadTomlServerNames(userConfig)
                .Where(name => !wanted.Contains(name, StringComparer.OrdinalIgnoreCase))
                .ToList();
            // Grok solo respeta un enabled = false de proyecto cuando la entrada trae tambien la
            // definicion; con la bandera suelta sigue arrancando el servidor del config de usuario.
            var disabledKnown = inherited
                .Where(catalog.Servers.ContainsKey)
                .Select(name => catalog.Servers[name])
                .ToList();
            var disabledUnknown = inherited
                .Where(name => !catalog.Servers.ContainsKey(name))
                .ToList();

            var path = Path.Combine(profile.ProjectPath, $".{client}", "config.toml");
            files.Add(new McpProfilePlanFile(
                client,
                path,
                McpProfileWriters.RenderToml(
                    Read(path),
                    client,
                    profile.Name,
                    catalog.CatalogPath,
                    Definitions(catalog, wanted),
                    disabledKnown,
                    disabledUnknown)));
        }

        return files;
    }

    private static IReadOnlyList<McpServerDefinition> Definitions(
        McpProfileCatalog catalog,
        IReadOnlyList<string> names) =>
        [.. names.Select(name => catalog.Servers[name])];

    private static McpProfile Find(McpProfileCatalog catalog, string profileName)
    {
        var name = (profileName ?? "").Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("Profile name cannot be empty.", nameof(profileName));
        }

        return catalog.Profiles.FirstOrDefault(profile =>
                   string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase))
               ?? throw new ArgumentException(
                   $"Unknown profile '{name}'. Available: {string.Join(", ", catalog.Profiles.Select(profile => profile.Name))}.",
                   nameof(profileName));
    }

    /// <summary>Clientes sobre los que se opera: los pedidos, o todos los que declare el perfil.</summary>
    private static IReadOnlyList<string> Scope(McpProfile profile, IReadOnlyList<string>? clients)
    {
        var declared = ClientsOf(profile);
        if (clients is null || clients.Count == 0)
        {
            return declared;
        }

        var scope = new List<string>();
        foreach (var raw in clients)
        {
            var client = (raw ?? "").Trim().ToLowerInvariant();
            if (!McpProfileClients.All.Contains(client))
            {
                throw new ArgumentException(
                    $"Unknown client '{raw}'. Expected {string.Join(", ", McpProfileClients.All)}.",
                    nameof(clients));
            }

            if (!declared.Contains(client))
            {
                throw new ArgumentException(
                    $"Profile '{profile.Name}' does not declare client '{client}'.",
                    nameof(clients));
            }

            if (!scope.Contains(client))
            {
                scope.Add(client);
            }
        }

        return scope;
    }

    private static IReadOnlyList<string> ClientsOf(McpProfile profile) =>
        [.. McpProfileClients.All.Where(profile.Clients.ContainsKey)];

    private static string? Read(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    private static string Detail(string? current, string desired)
    {
        if (current is null)
        {
            return $"no existe; se escribirian {Lines(desired)} lineas";
        }

        var before = current.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var after = desired.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var common = before.Intersect(after, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        var removed = before.Count(line => !common.Contains(line));
        var added = after.Count(line => !common.Contains(line));
        return $"{added} lineas nuevas, {removed} que se van";
    }

    private static int Lines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').Length;
}
