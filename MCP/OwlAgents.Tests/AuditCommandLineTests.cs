using OwlAgents.Cli;
using OwlAgents.Core.Audit;
using System.Text.Json;

namespace OwlAgents.Tests;

public sealed class AuditCommandLineTests
{
    [Fact]
    public void ManagedTranscriptFiltersAreAvailableInCliAndMcp()
    {
        var c = Assert.IsType<AuditCommand>(OwlCommandLine.Parse(["audit", "search", "--owl-managed", "--internal-session-id", "child"]));
        Assert.True(c.Filter.OwlManaged);
        Assert.Equal("child", c.Filter.InternalSessionId);
        var filter = new OwlAgents.Mcp.Mcp.AuditToolFilter { OwlManaged = true, InternalSessionId = "child" }.ToFilter();
        Assert.True(filter.OwlManaged);
        Assert.Equal("child", filter.InternalSessionId);
    }

    [Theory]
    [InlineData("sessions")]
    [InlineData("search")]
    [InlineData("stats")]
    public void CommandsShareFiltersAndJson(string operation)
    {
        var c = Assert.IsType<AuditCommand>(OwlCommandLine.Parse(["audit", operation,
            "--provider", "Pi", "--session", "native", "--cwd", "work", "--tool", "read", "--skill", "demo", "--ticket", "TASK-909",
            "--text", "literal.*", "--from", "2026-10-01T00:00:00Z", "--to", "2026-11-01T01:00:00+01:00",
            "--failures-only", "--confidence", "strong", "--json"]));
        Assert.Equal(operation, c.Operation); Assert.True(c.Json);
        Assert.Equal("pi", c.Filter.Provider); Assert.Equal("native", c.Filter.Session);
        Assert.Equal("work", c.Filter.Cwd); Assert.Equal("read", c.Filter.Tool);
        Assert.Equal("demo", c.Filter.Skill); Assert.Equal("TASK-909", c.Filter.Ticket); Assert.Equal("literal.*", c.Filter.Text);
        Assert.Equal("strong", c.Filter.Confidence); Assert.True(c.Filter.FailuresOnly);
        Assert.Equal(TimeSpan.Zero, c.Filter.From!.Value.Offset); Assert.Equal(TimeSpan.Zero, c.Filter.To!.Value.Offset);
    }

    [Fact]
    public void ShowUsesSourceOrderPageAndRequiresSession()
    {
        var c = Assert.IsType<AuditCommand>(OwlCommandLine.Parse(["audit", "show", "--session", "abc", "--offset", "2", "--limit", "5"]));
        Assert.Equal("abc", c.Filter.Session); Assert.Equal(2, c.Filter.Offset); Assert.Equal(5, c.Filter.Limit);
        Assert.Equal(200, Assert.IsType<AuditCommand>(OwlCommandLine.Parse(["audit", "show", "--session", "abc"])).Filter.Limit);
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(["audit", "show"]));
        Assert.IsType<HelpCommand>(OwlCommandLine.Parse(["audit", "--help"]));
    }

    public static TheoryData<string[]> InvalidArguments => new()
    {
        new[] { "audit", "start" }, new[] { "audit", "search", "--provider", "grok" },
        new[] { "audit", "search", "--provider", "--json" }, new[] { "audit", "search", "--text" },
        new[] { "audit", "search", "--confidence", "certain" }, new[] { "audit", "search", "--limit", "0" },
        new[] { "audit", "search", "--limit", "1001" }, new[] { "audit", "search", "--offset", "-1" },
        new[] { "audit", "search", "--offset", "100001" }, new[] { "audit", "search", "--offset", "many" },
        new[] { "audit", "search", "--from", "2026-10-01" }, new[] { "audit", "search", "--from", "2026-10-01T00:00:00" },
        new[] { "audit", "search", "--from", "2026-11-01T00:00:00Z", "--to", "2026-10-01T00:00:00Z" },
        new[] { "audit", "search", "--text", "one", "--text", "two" }, new[] { "audit", "search", "--regex", ".*" },
        new[] { "audit", "search", "--ticket", "TASK-9090x" },
        new[] { "audit", "show", "--session", "abc", "--text", "x" }, new[] { "audit", "stats", "--limit", "10" }
    };

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public void InvalidFlagsAreRejectedWithoutReadingFiles(string[] args) =>
        Assert.Throws<ArgumentException>(() => OwlCommandLine.Parse(args));

    [Theory]
    [InlineData("sessions", "sessions")]
    [InlineData("search", "events")]
    [InlineData("stats", "sessionCount")]
    [InlineData("show", "session")]
    public async Task RunnerReturnsCoherentJsonWithoutCallingApi(string operation, string property)
    {
        using var home = new AuditTestHome();
        using var output = new StringWriter(); using var error = new StringWriter();
        var command = new AuditCommand { Operation = operation, Json = true, Filter = new() { Session = "pi-one" } };
        Assert.Equal(0, await new AuditCliRunner(home.Service, output, error).RunAsync(command));
        using var json = JsonDocument.Parse(output.ToString());
        Assert.True(json.RootElement.TryGetProperty(property, out _));
        Assert.True(json.RootElement.TryGetProperty("coverage", out _));
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task RunnerReportsMissingSessionsAndHumanEvidence()
    {
        using var home = new AuditTestHome();
        using var output = new StringWriter(); using var error = new StringWriter();
        var runner = new AuditCliRunner(home.Service, output, error);
        Assert.Equal(1, await runner.RunAsync(new() { Operation = "show", Filter = new() { Session = "missing" } }));
        Assert.Contains("not found", error.ToString());
        Assert.Equal(0, await runner.RunAsync(new() { Operation = "search", Filter = new() { Skill = "demo:invoked" } }));
        Assert.Contains("exact, invocation", output.ToString());
    }
}
