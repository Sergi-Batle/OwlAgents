using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class CompactSessionRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? IdempotencyKey { get; set; }
}

[DataContract]
public sealed class CompactSessionRs
{
    [DataMember(Order = 1)] public string OperationId { get; set; } = "";
    [DataMember(Order = 2)] public string Status { get; set; } = "started";
}
