using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetAgentPromptsRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentID { get; set; }
}

