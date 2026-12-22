namespace OwlAgents.Core.Models;

/// <summary>
/// Un servidor MCP del catalogo <c>mcp_profiles/profiles.yaml</c>, ya resuelto: la ruta relativa del
/// DLL viene convertida a absoluta contra la raiz del catalogo, asi que el YAML no guarda rutas de
/// una maquina concreta y el fichero que se escribe si.
/// </summary>
/// <param name="Transport">
/// <c>stdio</c> (un proceso local con <see cref="Command"/> y <see cref="Args"/>) o <c>http</c> (un
/// endpoint en <see cref="Url"/>).
/// </param>
/// <param name="McpJson">Claves extra que se copian tal cual a la entrada de <c>.mcp.json</c>.</param>
/// <param name="Codex">Claves extra del bloque <c>[mcp_servers.&lt;nombre&gt;]</c> de codex.</param>
/// <param name="Grok">Claves extra del bloque <c>[mcp_servers.&lt;nombre&gt;]</c> de grok.</param>
public sealed record McpServerDefinition(
    string Name,
    string Transport,
    string? Command,
    IReadOnlyList<string> Args,
    string? Url,
    IReadOnlyDictionary<string, string> Env,
    IReadOnlyDictionary<string, object?> McpJson,
    IReadOnlyDictionary<string, object?> Codex,
    IReadOnlyDictionary<string, object?> Grok)
{
    public const string StdioTransport = "stdio";
    public const string HttpTransport = "http";
}

/// <summary>Un perfil: que servidores activa cada CLI dentro de un proyecto.</summary>
public sealed record McpProfile(
    string Name,
    string Project,
    string ProjectPath,
    string Description,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Clients);

/// <summary>Catalogo entero ya validado.</summary>
public sealed record McpProfileCatalog(
    string CatalogPath,
    string Root,
    int Version,
    IReadOnlyDictionary<string, McpServerDefinition> Servers,
    IReadOnlyList<McpProfile> Profiles);

/// <summary>Los cuatro clientes que sabe escribir el apply.</summary>
public static class McpProfileClients
{
    public const string Claude = "claude";
    public const string Codex = "codex";
    public const string Grok = "grok";
    public const string Pi = "pi";

    public static IReadOnlyList<string> All { get; } = [Claude, Codex, Grok, Pi];
}

/// <summary>Lo que un perfil activa en un cliente, tal como sale en <c>owl_mcp_profiles</c>.</summary>
public sealed record McpProfileClientPlan(
    string Client,
    IReadOnlyList<string> Servers,
    int Count);

public sealed record McpProfileSummary(
    string Name,
    string Project,
    string ProjectPath,
    string Description,
    IReadOnlyList<McpProfileClientPlan> Clients);

public sealed record McpProfileListResult(
    string CatalogPath,
    IReadOnlyList<McpProfileSummary> Profiles,
    IReadOnlyList<string> Servers,
    int Count);

/// <summary>
/// Un fichero de configuracion visto por el apply. <paramref name="Action"/> vale <c>unchanged</c>
/// (el disco ya dice lo mismo), <c>update</c>, <c>create</c> o <c>pending</c>, que es lo que
/// devuelve el status y el <c>dryRun</c> para un fichero que cambiaria.
/// </summary>
public sealed record McpProfileFileChange(
    string Client,
    string Path,
    string Action,
    string Detail);

public sealed record McpProfileStatusResult(
    string Profile,
    string Project,
    string ProjectPath,
    string CatalogPath,
    bool Matches,
    IReadOnlyList<McpProfileFileChange> Files,
    int PendingCount);

public sealed record McpProfileApplyResult(
    string Profile,
    string Project,
    string ProjectPath,
    string CatalogPath,
    bool DryRun,
    IReadOnlyList<string> Clients,
    IReadOnlyList<McpProfileFileChange> Files,
    int WrittenCount,
    int UnchangedCount);
