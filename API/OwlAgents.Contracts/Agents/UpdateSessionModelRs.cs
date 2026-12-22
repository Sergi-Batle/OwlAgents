using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class UpdateSessionModelRs
{
    [DataMember(Order = 1)] public AgentSessionData Session { get; set; } = new();
}
