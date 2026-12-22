using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AddAgentSessionConfigRs
{
    [DataMember(Order = 1)] public AgentSessionConfigData Data { get; set; } = new();
}
