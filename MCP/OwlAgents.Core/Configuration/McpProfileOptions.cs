namespace OwlAgents.Core.Configuration;

/// <summary>
/// De donde sale el catalogo de perfiles MCP.
/// </summary>
/// <remarks>
/// La ruta no se puede fijar a mano: el servidor corre desde
/// <c>&lt;Proyecto&gt;\MCP\artifacts\releases\&lt;timestamp&gt;\mcp</c>, que cambia en cada publicacion, y el
/// catalogo vive en la raiz del vault. Se sube desde el directorio del binario buscando
/// <c>mcp_profiles\profiles.yaml</c>, igual que hacen los scripts de skill para encontrar la raiz.
/// </remarks>
/// <param name="CodexUserConfigPath">
/// Config de usuario de codex. Solo se LEE, para saber que servidores hereda el proyecto y hay que
/// apagar cuando el perfil no los incluye.
/// </param>
/// <param name="GrokUserConfigPath">Lo mismo para grok.</param>
public sealed record McpProfileOptions(
    string CatalogPath,
    string CodexUserConfigPath,
    string GrokUserConfigPath)
{
    public const string CatalogDirectoryName = "mcp_profiles";
    public const string CatalogFileName = "profiles.yaml";

    /// <summary>Ruta explicita; gana sobre el sondeo hacia arriba.</summary>
    public const string PathVariable = "OWLAGENTS_MCP_PROFILES";
    public const string CodexConfigVariable = "OWLAGENTS_CODEX_CONFIG";
    public const string GrokConfigVariable = "OWLAGENTS_GROK_CONFIG";

    public static McpProfileOptions FromEnvironment()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new McpProfileOptions(
            ResolveCatalogPath(),
            ReadPath(CodexConfigVariable) ?? Path.Combine(home, ".codex", "config.toml"),
            ReadPath(GrokConfigVariable) ?? Path.Combine(home, ".grok", "config.toml"));
    }

    private static string ResolveCatalogPath()
    {
        if (ReadPath(PathVariable) is { } configured)
        {
            return configured;
        }

        var probed = Probe(AppContext.BaseDirectory) ?? Probe(Directory.GetCurrentDirectory());
        return probed ?? Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, CatalogDirectoryName, CatalogFileName));
    }

    private static string? ReadPath(string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
    }

    /// <summary>Primer <c>mcp_profiles\profiles.yaml</c> subiendo desde <paramref name="start"/>.</summary>
    internal static string? Probe(string start)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(start));
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, CatalogDirectoryName, CatalogFileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
