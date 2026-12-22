using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Contracts.Cache;
using OwlAgents.Database.Datas.Cache;

namespace OwlAgents.Core.Business.Cache;

public sealed class AgentsCacheBusiness(IAgentDbConnectionFactory factory, AgentsCacheDatabase db)
{
    public async Task<GetAgentsCacheRs> GetAsync(CancellationToken ct = default)
    {
        await using var conn = await factory.OpenAsync(ct);
        return await db.GetAsync(conn, ct);
    }
}
