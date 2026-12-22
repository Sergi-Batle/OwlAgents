using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AgentInputItemData
{
    [DataMember(Order = 1)] public string Type { get; set; } = "text";
    [DataMember(Order = 2)] public string? Text { get; set; }
    [DataMember(Order = 3)] public string? Name { get; set; }
    [DataMember(Order = 4)] public string? MimeType { get; set; }
    [DataMember(Order = 5)] public string? DataBase64 { get; set; }
    // Persisted image reference. Server populates it; clients never need to send it.
    [DataMember(Order = 6)] public string? AttachmentId { get; set; }
}
