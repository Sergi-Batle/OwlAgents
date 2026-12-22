using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetMcpsRs
{
    [DataMember(Order = 1)] public List<McpData> Mcps { get; set; } = [];
}
