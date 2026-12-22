using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Salida/logs de una sesion. AfterSeq permite resume incremental (pide solo lo nuevo).
[DataContract]
public sealed class GetSessionOutputRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public long AfterSeq { get; set; }
    [DataMember(Order = 3)] public int MaxLines { get; set; } = 500;
    [DataMember(Order = 4)] public bool IncludeSessionDetails { get; set; } = true;
    // Omit unchanged usage when the caller already observed this ledger checkpoint.
    [DataMember(Order = 5)] public long? KnownUsageThroughSeq { get; set; }
}
