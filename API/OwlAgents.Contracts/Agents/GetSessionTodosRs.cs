using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetSessionTodosRs
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string Provider { get; set; } = "";
    [DataMember(Order = 3)] public bool NotModified { get; set; }
    [DataMember(Order = 4)] public AgentTodoSnapshot? Snapshot { get; set; }
}
