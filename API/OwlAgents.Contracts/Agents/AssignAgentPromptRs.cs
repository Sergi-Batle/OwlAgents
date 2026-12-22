using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AssignAgentPromptRs
{
    [DataMember(Order = 1)] public AgentPromptData Data { get; set; } = new();
}

