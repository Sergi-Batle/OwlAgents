namespace OwlAgents.Core.Services.Agents;

// Resolucion de proveedor por clave (o alias). Sustituye a las cadenas de if/else por provider del
// runtime y a los IsXxxProvider estaticos de cada manager.
public interface IAgentProviderRegistry
{
    IReadOnlyList<IAgentProvider> Providers { get; }

    // null si la clave no corresponde a ningun proveedor registrado.
    IAgentProvider? Find(string? providerKey);

    // Igual que Find pero lanza AgentException(PROVIDER_NOT_SUPPORTED) en vez de devolver null.
    IAgentProvider Resolve(string? providerKey);
}

public sealed class AgentProviderRegistry : IAgentProviderRegistry
{
    private readonly Dictionary<string, IAgentProvider> _byKey;

    public AgentProviderRegistry(IEnumerable<IAgentProvider> providers)
    {
        Providers = providers.ToList();
        _byKey = new Dictionary<string, IAgentProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in Providers)
        {
            _byKey[provider.Key.Trim()] = provider;
            foreach (var alias in provider.Aliases)
                if (!string.IsNullOrWhiteSpace(alias))
                    _byKey[alias.Trim()] = provider;
        }
    }

    public IReadOnlyList<IAgentProvider> Providers { get; }

    public IAgentProvider? Find(string? providerKey)
    {
        if (string.IsNullOrWhiteSpace(providerKey)) return null;
        return _byKey.TryGetValue(providerKey.Trim(), out var provider) ? provider : null;
    }

    public IAgentProvider Resolve(string? providerKey)
        => Find(providerKey) ?? throw new AgentException(AgentErrorCodes.ProviderNotSupported,
            $"Provider '{providerKey}' sin integracion directa.");
}
