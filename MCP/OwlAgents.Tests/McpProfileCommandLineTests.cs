using OwlAgents.Cli;

namespace OwlAgents.Tests;

public sealed class McpProfileCommandLineTests
{
    [Fact]
    public void ListAcceptsJsonAndClientFilters()
    {
        var command = Assert.IsType<McpProfileListCommand>(
            OwlCommandLine.Parse(["mcp-profile", "list", "--json", "--client", "Codex"]));

        Assert.True(command.Json);
        Assert.Equal(["codex"], command.Clients);
    }

    [Fact]
    public void StatusRequiresProfile()
    {
        var error = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(["mcp-profile", "status"]));

        Assert.Contains("--profile", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyKeepsEveryClientAndTheDryRunFlag()
    {
        var command = Assert.IsType<McpProfileApplyCommand>(OwlCommandLine.Parse(
            ["mcp-profile", "apply", "--profile", "owl-minimo", "--client", "claude", "--client", "pi", "--dry-run"]));

        Assert.Equal("owl-minimo", command.Profile);
        Assert.Equal(["claude", "pi"], command.Clients);
        Assert.True(command.DryRun);
        Assert.False(command.Json);
    }

    [Fact]
    public void UnknownClientIsRejectedByTheParserSoItExitsAsABadCommandLine()
    {
        var error = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(
            ["mcp-profile", "apply", "--profile", "owl-actual", "--client", "emacs"]));

        Assert.Contains("--client", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UnknownSubcommandIsRejected()
    {
        var error = Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(["mcp-profile", "aplicar"]));

        Assert.Contains("list, status, apply", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void UsageDocumentsTheCommand()
    {
        Assert.Contains("owlagents mcp-profile apply", OwlCommandLine.Usage, StringComparison.Ordinal);
    }
}
