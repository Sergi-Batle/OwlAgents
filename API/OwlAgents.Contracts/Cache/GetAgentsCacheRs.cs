using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Entities.Lookup;
using OwlAgents.BaseTypes.Entities.Prompt;

namespace OwlAgents.Contracts.Cache;

// Contrapartida de GetOwlDesktopCacheRs para el servidor de agentes: todo lo que un cliente necesita
// para pintar la seccion de agentes sin encadenar llamadas (un solo round-trip contra
// owl.vw_OwlAgentsCache).
[DataContract]
public sealed class GetAgentsCacheRs
{
    [DataMember(Order = 1)] public DateTime GeneratedAtUtc { get; set; }
    [DataMember(Order = 2)] public List<PromptData> Prompts { get; set; } = [];
    [DataMember(Order = 3)] public List<AgentProviderTypeData> AgentProviders { get; set; } = [];
    [DataMember(Order = 4)] public List<LlmTypeData> LlmTypes { get; set; } = [];
    [DataMember(Order = 5)] public List<MachineData> Machines { get; set; } = [];
    [DataMember(Order = 6)] public List<AgentSessionData> Sessions { get; set; } = [];
    [DataMember(Order = 7)] public List<AgentConfigData> AgentConfigs { get; set; } = [];
    [DataMember(Order = 8)] public List<SkillData> Skills { get; set; } = [];
    [DataMember(Order = 9)] public List<AgentSessionConfigData> SessionConfigs { get; set; } = [];

    /// <summary>Catalogo owl.TicketStatus, leido de the issue tracker para poder atar un preset a una fase.</summary>
    [DataMember(Order = 10)] public List<TicketStatusData> TicketStatuses { get; set; } = [];
    [DataMember(Order = 11)] public List<BotData> Bots { get; set; } = [];
    [DataMember(Order = 12)] public List<BotShapeTypeData> BotShapeTypes { get; set; } = [];
}
