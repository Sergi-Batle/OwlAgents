using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AssignAgentPromptRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentID { get; set; }
    [DataMember(Order = 2)] public int PromptID { get; set; }
}

