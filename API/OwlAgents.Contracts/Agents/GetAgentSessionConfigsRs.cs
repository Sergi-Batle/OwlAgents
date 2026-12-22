using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetAgentSessionConfigsRs
{
    [DataMember(Order = 1)] public List<AgentSessionConfigData> SessionConfigs { get; set; } = [];
}
