using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class SessionFileChangePayload
{
    [DataMember(Order = 1)] public string Path { get; set; } = "";
    [DataMember(Order = 2)] public string Kind { get; set; } = "update";
    [DataMember(Order = 3)] public string Diff { get; set; } = "";
}
