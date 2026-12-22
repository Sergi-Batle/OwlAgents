using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

/// <summary>Un patch de fichero persistido en la cronología de una sesión.</summary>
[DataContract]
public sealed class SessionFileChangeData
{
    [DataMember(Order = 1)] public long Seq { get; set; }
    [DataMember(Order = 2)] public string Path { get; set; } = "";
    [DataMember(Order = 3)] public string Kind { get; set; } = "update";
    [DataMember(Order = 4)] public string Diff { get; set; } = "";
    [DataMember(Order = 5)] public DateTime Ts { get; set; }
}
