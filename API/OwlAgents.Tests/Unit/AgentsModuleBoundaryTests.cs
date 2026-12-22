using System.Reflection;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Webhooks;
using Xunit;

namespace OwlAgents.Tests.Unit;

// Keep the runtime independent of other products and application layers.
public sealed class AgentsModuleBoundaryTests
{
    [Fact]
    public void AgentsModule_DoesNotReferenceSiblingProducts()
    {
        var module = typeof(AgentSessionBusiness).Assembly;

        Assert.Equal("OwlAgents.Core", module.GetName().Name);
        Assert.DoesNotContain(module.GetReferencedAssemblies(),
            reference => reference.Name is not null &&
                         (reference.Name.StartsWith("Owl", StringComparison.Ordinal) &&
                          !reference.Name.StartsWith("OwlAgents.", StringComparison.Ordinal)));
    }

    [Fact]
    public void AgentsModule_OnlyReferencesLowerLayers()
    {
        var owlReferences = typeof(AgentSessionBusiness).Assembly.GetReferencedAssemblies()
            .Select(reference => reference.Name)
            .Where(name => name is not null &&
                           (name.StartsWith("Owl", StringComparison.Ordinal)))
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToList();

        Assert.Equal(
            ["OwlAgents.BaseTypes", "OwlAgents.Contracts", "OwlAgents.Database"],
            owlReferences);
    }

    // La firma es el unico modo que tiene el receptor de comprobar que el evento sale de OwlAgents.
    [Fact]
    public void WebhookSignature_IsStableHmacSha256OfBody()
    {
        const string body = """{"event":"session.status"}""";

        var signature = WebhookSessionStatusObserver.Sign("secreto", body);

        Assert.Equal(64, signature.Length);
        Assert.Equal(signature, WebhookSessionStatusObserver.Sign("secreto", body));
        Assert.NotEqual(signature, WebhookSessionStatusObserver.Sign("otro", body));
        Assert.NotEqual(signature, WebhookSessionStatusObserver.Sign("secreto", body + " "));
    }

    [Fact]
    public async Task WebhookDestination_BlocksPrivateNetworksOutsideDevelopment()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AgentWebhookBusiness.ValidateDestinationAsync(new Uri("https://127.0.0.1/hook"),
                development: false, CancellationToken.None));
        await AgentWebhookBusiness.ValidateDestinationAsync(new Uri("http://127.0.0.1/hook"),
            development: true, CancellationToken.None);
    }
}
