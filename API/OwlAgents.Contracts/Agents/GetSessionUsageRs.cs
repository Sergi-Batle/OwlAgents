using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetSessionUsageRs
{
    [DataMember(Order = 1)] public SessionUsageData? Summary { get; set; }
    [DataMember(Order = 2)] public List<SessionUsageData> History { get; set; } = [];
    [DataMember(Order = 3)] public long LastUsageId { get; set; }
}
