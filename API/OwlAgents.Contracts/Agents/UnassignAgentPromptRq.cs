using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class UnassignAgentPromptRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentPromptID { get; set; }
}

