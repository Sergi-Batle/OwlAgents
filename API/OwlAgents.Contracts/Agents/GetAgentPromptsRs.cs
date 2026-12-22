using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetAgentPromptsRs
{
    [DataMember(Order = 1)] public List<AgentPromptData> Prompts { get; set; } = [];
}

