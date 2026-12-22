using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class DeleteAgentSessionConfigRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentSessionConfigID { get; set; }
}
