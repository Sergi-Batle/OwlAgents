using OwlAgents.Core.Configuration;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;
using System.Text.Json;

namespace OwlAgents.Tests;

/// <summary>
/// El apply escribe configuracion real de clientes, asi que estas pruebas trabajan sobre un vault de
/// mentira en un directorio temporal: catalogo, proyecto y configs de usuario propios.
/// </summary>
public sealed class McpProfileServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "owl-mcp-profiles-" + Guid.NewGuid().ToString("N"));

    private string ProjectPath => Path.Combine(_root, "project");

    private string McpJsonPath => Path.Combine(ProjectPath, ".mcp.json");

    private string ClaudeSettingsPath => Path.Combine(ProjectPath, ".claude", "settings.local.json");

    private string CodexConfigPath => Path.Combine(ProjectPath, ".codex", "config.toml");

    private string GrokConfigPath => Path.Combine(ProjectPath, ".grok", "config.toml");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void ApplyWritesEveryClientFileFromTheProfile()
    {
        var service = Build();

        var result = service.Apply("completo");

        Assert.False(result.DryRun);
        Assert.Equal(4, result.Files.Count);
        Assert.Equal(4, result.WrittenCount);

        var mcpJson = JsonDocument.Parse(File.ReadAllText(McpJsonPath)).RootElement
            .GetProperty("mcpServers");
        Assert.Equal(
            ["alfa", "beta", "remoto"],
            mcpJson.EnumerateObject().Select(entry => entry.Name).ToArray());
        Assert.Equal("stdio", mcpJson.GetProperty("alfa").GetProperty("type").GetString());
        Assert.Equal("dotnet", mcpJson.GetProperty("alfa").GetProperty("command").GetString());
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "Alfa/MCP/artifacts/current/Alfa.Mcp.dll")),
            mcpJson.GetProperty("alfa").GetProperty("args")[0].GetString());
        Assert.Equal(600000, mcpJson.GetProperty("alfa").GetProperty("requestTimeoutMs").GetInt32());
        Assert.Equal("http", mcpJson.GetProperty("remoto").GetProperty("type").GetString());
        Assert.Equal("https://example.invalid/mcp", mcpJson.GetProperty("remoto").GetProperty("url").GetString());

        var settings = JsonDocument.Parse(File.ReadAllText(ClaudeSettingsPath)).RootElement;
        Assert.Equal(
            ["alfa", "beta"],
            settings.GetProperty("enabledMcpjsonServers").EnumerateArray().Select(entry => entry.GetString()!).ToArray());
        Assert.Equal(
            ["remoto"],
            settings.GetProperty("disabledMcpjsonServers").EnumerateArray().Select(entry => entry.GetString()!).ToArray());
        Assert.False(settings.GetProperty("enableAllProjectMcpServers").GetBoolean());

        var codex = File.ReadAllText(CodexConfigPath);
        Assert.Contains("[mcp_servers.alfa]", codex, StringComparison.Ordinal);
        Assert.Contains("tool_timeout_sec = 7500", codex, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.alfa.env]", codex, StringComparison.Ordinal);
        Assert.Contains("ALFA_MODE = \"debug\"", codex, StringComparison.Ordinal);

        var grok = File.ReadAllText(GrokConfigPath);
        Assert.Contains("[mcp_servers.remoto]", grok, StringComparison.Ordinal);
        Assert.Contains("url = \"https://example.invalid/mcp\"", grok, StringComparison.Ordinal);
        Assert.Contains("[plugins]", grok, StringComparison.Ordinal);
        Assert.Contains("disabled = [\"context-mode\"]", grok, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyDisablesWhatTheUserConfigWouldInheritAndTheProfileDoesNotWant()
    {
        var service = Build();

        service.Apply("minimo");

        var codex = File.ReadAllText(CodexConfigPath);
        // heredado del config de usuario y fuera del perfil: sin enabled = false seguiria cargandose.
        // Va con su definicion entera porque grok ignora una entrada que solo lleve la bandera.
        Assert.Contains(
            "[mcp_servers.heredado]\r\ncommand = \"node\"\r\nargs = [\"server.js\"]\r\nenabled = false",
            codex,
            StringComparison.Ordinal);
        // beta tambien esta en el config de usuario, asi que el perfil minimo tiene que apagarlo.
        Assert.Contains("[mcp_servers.beta]", codex, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.alfa]\r\ncommand =", codex, StringComparison.Ordinal);
        Assert.DoesNotContain("[mcp_servers.remoto]", codex, StringComparison.Ordinal);

        // Un nombre que solo esta en el config de usuario no tiene definicion que copiar: se apaga
        // con la bandera suelta, que es lo unico posible (codex la respeta; grok, no).
        Assert.Contains("[mcp_servers.solo-usuario]\r\nenabled = false", codex, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyPreservesForeignContentInEveryFile()
    {
        Directory.CreateDirectory(Path.Combine(ProjectPath, ".claude"));
        Directory.CreateDirectory(Path.Combine(ProjectPath, ".grok"));
        File.WriteAllText(ClaudeSettingsPath, """
            {
              "permissions": { "allow": ["Bash(ls:*)"] },
              "enableAllProjectMcpServers": true
            }
            """);
        File.WriteAllText(GrokConfigPath, """
            [plugins]
            disabled = ["context-mode"]

            [mcp_servers.viejo]
            command = "dotnet"
            enabled = true
            """);

        Build().Apply("completo");

        var settings = JsonDocument.Parse(File.ReadAllText(ClaudeSettingsPath)).RootElement;
        Assert.Equal(
            "Bash(ls:*)",
            settings.GetProperty("permissions").GetProperty("allow")[0].GetString());

        var grok = File.ReadAllText(GrokConfigPath);
        Assert.Contains("[plugins]", grok, StringComparison.Ordinal);
        Assert.Contains("disabled = [\"context-mode\"]", grok, StringComparison.Ordinal);
        Assert.DoesNotContain("[mcp_servers.viejo]", grok, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyGrokDisablesContextModeEvenWhenPluginsSectionIsEmpty()
    {
        Directory.CreateDirectory(Path.Combine(ProjectPath, ".grok"));
        File.WriteAllText(GrokConfigPath, """
            [plugins]

            [mcp_servers.viejo]
            command = "dotnet"
            enabled = true
            """);

        Build().Apply("completo");

        var grok = File.ReadAllText(GrokConfigPath);
        Assert.Contains("[plugins]", grok, StringComparison.Ordinal);
        Assert.Contains("disabled = [\"context-mode\"]", grok, StringComparison.Ordinal);
        Assert.DoesNotContain("[mcp_servers.viejo]", grok, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyKeepsTheCommentsTheFileAlreadyHadOnEveryPass()
    {
        Directory.CreateDirectory(Path.Combine(ProjectPath, ".codex"));
        File.WriteAllText(CodexConfigPath, "# Configuracion local de codex.\r\n# La escribio una persona.\r\n");
        var service = Build();

        service.Apply("completo");
        var second = service.Apply("completo");

        var codex = File.ReadAllText(CodexConfigPath);
        Assert.Contains("# Configuracion local de codex.", codex, StringComparison.Ordinal);
        Assert.Contains("# La escribio una persona.", codex, StringComparison.Ordinal);
        // La cabecera generada se reemplaza, no se acumula.
        Assert.Equal(1, codex.Split("# Generado por owl_mcp_profile_apply").Length - 1);
        Assert.Equal(0, second.WrittenCount);
    }

    [Fact]
    public void ApplyIsIdempotentAndStatusAgreesWithIt()
    {
        var service = Build();
        service.Apply("completo");

        var second = service.Apply("completo");
        Assert.Equal(0, second.WrittenCount);
        Assert.Equal(4, second.UnchangedCount);

        var status = service.Status("completo");
        Assert.True(status.Matches);
        Assert.Equal(0, status.PendingCount);
        Assert.All(status.Files, file => Assert.Equal("unchanged", file.Action));
    }

    [Fact]
    public void DryRunReportsThePlanAndWritesNothing()
    {
        var service = Build();

        var result = service.Apply("completo", clients: null, dryRun: true);

        Assert.True(result.DryRun);
        Assert.Equal(0, result.WrittenCount);
        Assert.All(result.Files, file => Assert.Equal("pending", file.Action));
        Assert.False(File.Exists(McpJsonPath));
        Assert.False(File.Exists(CodexConfigPath));
    }

    [Fact]
    public void ApplyLimitedToOneClientLeavesTheOthersAlone()
    {
        var service = Build();

        var result = service.Apply("completo", [McpProfileClients.Codex]);

        Assert.Equal([McpProfileClients.Codex], result.Clients);
        Assert.True(File.Exists(CodexConfigPath));
        Assert.False(File.Exists(McpJsonPath));
        Assert.False(File.Exists(GrokConfigPath));
    }

    [Fact]
    public void StatusDetectsDriftAgainstTheProfile()
    {
        var service = Build();
        service.Apply("completo");
        File.WriteAllText(CodexConfigPath, "[mcp_servers.otro]\r\nenabled = true\r\n");

        var status = service.Status("completo");

        Assert.False(status.Matches);
        Assert.Equal(1, status.PendingCount);
        Assert.Equal(
            "pending",
            status.Files.Single(file => file.Path == CodexConfigPath).Action);
    }

    [Fact]
    public void ListReturnsEveryProfileWithItsClients()
    {
        var result = Build().List();

        Assert.Equal(2, result.Count);
        Assert.Contains("completo", result.Profiles.Select(profile => profile.Name));
        Assert.Equal(["alfa", "beta", "heredado", "remoto"], result.Servers);
        var completo = result.Profiles.Single(profile => profile.Name == "completo");
        Assert.Equal(
            [McpProfileClients.Claude, McpProfileClients.Codex, McpProfileClients.Grok, McpProfileClients.Pi],
            completo.Clients.Select(client => client.Client).ToArray());
    }

    [Fact]
    public void UnknownProfileClientAndServerAreRejected()
    {
        var service = Build();

        Assert.Throws<ArgumentException>(() => service.Apply("no-existe"));
        Assert.Throws<ArgumentException>(() => service.Apply("completo", ["emacs"]));
        // El perfil minimo no declara grok: pedirlo es un error, no un apply vacio silencioso.
        Assert.Throws<ArgumentException>(() => service.Apply("minimo", [McpProfileClients.Grok]));

        var broken = Build("""
            version: 1
            projects:
              demo:
                path: PROJECT_PATH
            servers:
              alfa:
                command: dotnet
                dll: Alfa/MCP/artifacts/current/Alfa.Mcp.dll
            profiles:
              roto:
                project: demo
                clients:
                  claude: [fantasma]
            """);
        var error = Assert.Throws<InvalidOperationException>(() => broken.List());
        Assert.Contains("fantasma", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ClaudeMustBeASubsetOfPiBecauseTheyShareMcpJson()
    {
        var service = Build("""
            version: 1
            projects:
              demo:
                path: PROJECT_PATH
            servers:
              alfa:
                command: dotnet
                dll: Alfa/MCP/artifacts/current/Alfa.Mcp.dll
              beta:
                command: dotnet
                dll: Beta/MCP/artifacts/current/Beta.Mcp.dll
            profiles:
              roto:
                project: demo
                clients:
                  pi: [alfa]
                  claude: [alfa, beta]
            """);

        var error = Assert.Throws<InvalidOperationException>(() => service.List());

        Assert.Contains("subset of pi", error.Message, StringComparison.Ordinal);
    }

    private McpProfileService Build(string? catalog = null)
    {
        Directory.CreateDirectory(ProjectPath);
        Directory.CreateDirectory(Path.Combine(_root, "mcp_profiles"));

        var codexUser = Path.Combine(_root, "user", ".codex", "config.toml");
        var grokUser = Path.Combine(_root, "user", ".grok", "config.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(codexUser)!);
        Directory.CreateDirectory(Path.GetDirectoryName(grokUser)!);
        File.WriteAllText(codexUser, """
            [mcp_servers.heredado]
            command = "node"

            [mcp_servers.beta]
            command = "dotnet"

            [mcp_servers.solo-usuario]
            command = "node"
            """);
        File.WriteAllText(grokUser, """
            [mcp_servers.heredado]
            url = "http://127.0.0.1:1/mcp"
            """);

        var catalogPath = Path.Combine(_root, "mcp_profiles", "profiles.yaml");
        File.WriteAllText(catalogPath, (catalog ?? DefaultCatalog).Replace(
            "PROJECT_PATH", ProjectPath.Replace("\\", "/"), StringComparison.Ordinal));

        return new McpProfileService(new McpProfileOptions(catalogPath, codexUser, grokUser));
    }

    private const string DefaultCatalog = """
        version: 1

        projects:
          demo:
            path: PROJECT_PATH

        servers:
          alfa:
            command: dotnet
            dll: Alfa/MCP/artifacts/current/Alfa.Mcp.dll
            env:
              ALFA_MODE: debug
            mcpJson:
              requestTimeoutMs: 600000
            codex:
              tool_timeout_sec: 7500
          beta:
            command: dotnet
            dll: Beta/MCP/artifacts/current/Beta.Mcp.dll
          remoto:
            transport: http
            url: https://example.invalid/mcp
          heredado:
            command: node
            args: [server.js]

        profiles:
          completo:
            project: demo
            description: Todo el catalogo.
            clients:
              pi: [alfa, beta, remoto]
              claude: [alfa, beta]
              codex: [alfa, beta]
              grok: [alfa, remoto]
          minimo:
            project: demo
            description: Solo alfa.
            clients:
              pi: [alfa]
              claude: [alfa]
              codex: [alfa]
        """;
}
