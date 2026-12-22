using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetSessionsRs
{
    [DataMember(Order = 1)] public List<AgentSessionData> Sessions { get; set; } = [];
    // Null for older unpaged callers/servers; always populated for new paged requests.
    [DataMember(Order = 2)] public int? Total { get; set; }
}
