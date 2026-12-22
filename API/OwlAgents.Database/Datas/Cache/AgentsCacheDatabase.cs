using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Text.Json;
using OwlAgents.Contracts.Cache;

namespace OwlAgents.Database.Datas.Cache;

// Un unico round-trip con todo lo que un cliente necesita de agentes al arrancar (mig. 036,
// owl.vw_OwlAgentsCache). Espeja lo que the issue tracker hace con owl.vw_AgentCache.
public sealed class AgentsCacheDatabase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<GetAgentsCacheRs> GetAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = new AgentDbCommand("""
            SELECT GeneratedAtUtc, Prompts, AgentProviders, LlmTypes, Machines, Sessions, AgentConfigs,
                   Skills, SessionConfigs, TicketStatuses, Bots, BotShapeTypes
            FROM owl.vw_OwlAgentsCache;
            """, conn);

        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw new InvalidOperationException("owl.vw_OwlAgentsCache no devolvio filas.");

        return new GetAgentsCacheRs
        {
            GeneratedAtUtc = r.GetDateTime(0),
            Prompts = ReadJson<List<OwlAgents.BaseTypes.Entities.Prompt.PromptData>>(r, 1),
            AgentProviders = ReadJson<List<OwlAgents.BaseTypes.Entities.Lookup.AgentProviderTypeData>>(r, 2),
            LlmTypes = ReadJson<List<OwlAgents.BaseTypes.Entities.Lookup.LlmTypeData>>(r, 3),
            Machines = ReadJson<List<OwlAgents.BaseTypes.Entities.Agents.MachineData>>(r, 4),
            Sessions = ReadJson<List<OwlAgents.BaseTypes.Entities.Agents.AgentSessionData>>(r, 5),
            AgentConfigs = ReadJson<List<OwlAgents.BaseTypes.Entities.Agent.AgentConfigData>>(r, 6),
            Skills = ReadJson<List<OwlAgents.BaseTypes.Entities.Lookup.SkillData>>(r, 7),
            SessionConfigs = ReadJson<List<OwlAgents.BaseTypes.Entities.Agent.AgentSessionConfigData>>(r, 8),
            TicketStatuses = ReadJson<List<OwlAgents.BaseTypes.Entities.Lookup.TicketStatusData>>(r, 9),
            Bots = ReadJson<List<OwlAgents.BaseTypes.Entities.Agent.BotData>>(r, 10),
            BotShapeTypes = ReadJson<List<OwlAgents.BaseTypes.Entities.Agent.BotShapeTypeData>>(r, 11)
        };
    }

    private static T ReadJson<T>(DbDataReader r, int ordinal)
        => JsonSerializer.Deserialize<T>(r.IsDBNull(ordinal) ? "[]" : r.GetString(ordinal), JsonOptions)
           ?? throw new InvalidOperationException("JSON invalido en owl.vw_OwlAgentsCache.");
}
