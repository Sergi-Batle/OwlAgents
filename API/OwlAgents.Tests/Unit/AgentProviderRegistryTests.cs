using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Unit;

// El contrato de extensibilidad: un proveedor nuevo se enruta con solo registrarlo, sin tocar
// LocalAgentRuntime ni AgentSessionBusiness.
public sealed class AgentProviderRegistryTests
{
    [Fact]
    public void Find_ResolvesByKeyAndAlias_CaseInsensitive()
    {
        var claude = new FakeAgentProvider("claude", aliases: ["claude-code"]);
        var registry = new AgentProviderRegistry([claude, new FakeAgentProvider("codex")]);

        Assert.Same(claude, registry.Find("claude"));
        Assert.Same(claude, registry.Find("CLAUDE"));
        Assert.Same(claude, registry.Find("claude-code"));
        Assert.Null(registry.Find("no-existe"));
        Assert.Null(registry.Find(null));
    }

    [Fact]
    public void Resolve_UnknownProvider_ThrowsAgentExceptionWithStableCode()
    {
        var registry = new AgentProviderRegistry([new FakeAgentProvider("claude")]);

        var ex = Assert.Throws<AgentException>(() => registry.Resolve("gemini"));
        Assert.Equal(AgentErrorCodes.ProviderNotSupported, ex.Code);
    }

    [Fact]
    public void StartFailed_ComposesPerProviderCode_PreservingHistoricValues()
    {
        Assert.Equal("CLAUDE_START_FAILED", AgentErrorCodes.StartFailed("claude"));
        Assert.Equal("CODEX_START_FAILED", AgentErrorCodes.StartFailed("codex"));
        Assert.Equal("CLAUDE_CODE_START_FAILED", AgentErrorCodes.StartFailed("claude-code"));
        Assert.Equal("START_FAILED", AgentErrorCodes.StartFailed(null));
    }

    [Fact]
    public async Task LocalRuntime_RoutesStartToRegisteredProvider_WithoutTouchingTheRuntimeCode()
    {
        // Proveedor que no existe en produccion: si el enrutado sigue siendo por if/else, esto falla.
        var acme = new FakeAgentProvider("acme");
        var other = new FakeAgentProvider("claude");
        var runtime = BuildRuntime(acme, other);

        await runtime.StartSessionAsync(new StartSessionCommand
        {
            InternalSessionId = "s1", MachineId = "M", Provider = "acme", Repo = @"C:\repo", Prompt = "hola"
        });

        var command = Assert.Single(acme.Starts);
        Assert.Equal("s1", command.InternalSessionId);
        Assert.Empty(other.Starts);
    }

    [Fact]
    public async Task LocalRuntime_AliasReachesTheSameProvider()
    {
        var claude = new FakeAgentProvider("claude", aliases: ["claude-code"]);
        var runtime = BuildRuntime(claude);

        await runtime.StartSessionAsync(new StartSessionCommand
        {
            InternalSessionId = "s2", MachineId = "M", Provider = "claude-code", Repo = @"C:\repo", Prompt = "hola"
        });

        Assert.Single(claude.Starts);
    }

    private static LocalAgentRuntime BuildRuntime(params IAgentProvider[] providers)
    {
        // El scope factory solo se usa en los caminos que tocan DB (error/reconcile), no en este test.
        var services = new ServiceCollection().BuildServiceProvider();
        return new LocalAgentRuntime(
            new AgentProviderRegistry(providers),
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()),
            NullLogger<LocalAgentRuntime>.Instance);
    }
}
