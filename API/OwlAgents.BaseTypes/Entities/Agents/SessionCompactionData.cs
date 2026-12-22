using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

[DataContract]
public sealed class SessionCompactionData
{
    [DataMember(Order = 1)] public string OperationId { get; set; } = "";
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string Status { get; set; } = "started";
    [DataMember(Order = 4)] public string? Reason { get; set; }
    [DataMember(Order = 5)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 6)] public DateTime? CompletedAt { get; set; }
}
