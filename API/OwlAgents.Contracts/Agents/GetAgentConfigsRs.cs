using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetAgentConfigsRs
{
    [DataMember(Order = 1)] public List<AgentConfigData> Agents { get; set; } = [];
}

