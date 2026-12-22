using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class StopSessionRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? IdempotencyKey { get; set; }
}
