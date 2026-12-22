using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

[DataContract]
public sealed class McpData
{
    [DataMember(Order = 1)] public int McpID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
}
