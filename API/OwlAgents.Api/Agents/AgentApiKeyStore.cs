using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Api.Agents;

/// <summary>
/// Data access seam for the ORIGINAL API-key handler, not an alternate credential provider.
/// Implementations must perform the enabled-key lookup by SHA256, never accept a raw token.
/// Only trusted host DI can replace this store. Normal requests retain their best-effort Touch.
/// </summary>
public interface IAgentApiKeyStore
{
    // Reference identity for coalescing validation within one host. Different stores/databases
    // must not share a partition. The default SQL adapter uses its connection factory instance.
    object ValidationPartition => this;
    ValueTask<IAgentApiKeySession> OpenAsync(CancellationToken ct);
}

public interface IAgentApiKeySession : IAsyncDisposable
{
    Task<AgentApiClientData?> GetByTokenHashAsync(string tokenHash, CancellationToken ct);
    Task TouchAsync(string clientId, DateTime seenAtUtc, CancellationToken ct);
}

internal sealed class SqlAgentApiKeyStore(IAgentDbConnectionFactory factory, AgentApiClientDatabase clients) : IAgentApiKeyStore
{
    public object ValidationPartition => factory;
    public async ValueTask<IAgentApiKeySession> OpenAsync(CancellationToken ct)
        => new Session(await factory.OpenAsync(ct), clients);

    private sealed class Session(DbConnection connection, AgentApiClientDatabase clients) : IAgentApiKeySession
    {
        public Task<AgentApiClientData?> GetByTokenHashAsync(string hash, CancellationToken ct)
            => clients.GetByTokenHashAsync(connection, hash, ct); // Existing SELECT ... IsEnabled = 1, unchanged.
        public Task TouchAsync(string clientId, DateTime seen, CancellationToken ct)
            => clients.TouchAsync(connection, clientId, seen, ct); // Existing UPDATE, never called by visual RO.
        public ValueTask DisposeAsync() => connection.DisposeAsync();
    }
}
