using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

[DataContract]
public sealed class AgentSessionAttachmentData
{
    [DataMember(Order = 1)] public string AttachmentId { get; set; } = "";
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string Name { get; set; } = "";
    [DataMember(Order = 4)] public string MimeType { get; set; } = "";
    [DataMember(Order = 5)] public long Length { get; set; }
    [DataMember(Order = 6)] public DateTime CreatedAt { get; set; }
}
