using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetSessionFileChangesRs
{
    [DataMember(Order = 1)] public List<SessionFileChangeData> Changes { get; set; } = [];
}
