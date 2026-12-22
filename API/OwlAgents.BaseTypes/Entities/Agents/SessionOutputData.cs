using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Una linea/evento de salida de una sesion (owl.AgentSessionOutput). Seq es monotono por sesion:
// permite dedup y resume (el movil pide desde AfterSeq).
// MessageId agrupa filas append-only de un mensaje logico; Phase=part|final|rewrite.
// El texto logico del mensaje = concatenacion de Chunk por Seq (final solo aporta sufijo).
[DataContract]
public sealed class SessionOutputData
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public long Seq { get; set; }
    [DataMember(Order = 3)] public string Stream { get; set; } = "agent";
    [DataMember(Order = 4)] public string Chunk { get; set; } = "";
    [DataMember(Order = 5)] public DateTime Ts { get; set; }
    [DataMember(Order = 6)] public string? MessageId { get; set; }
    [DataMember(Order = 7)] public string Phase { get; set; } = "final";
    [DataMember(Order = 8)] public string? Title { get; set; }
    [DataMember(Order = 9)] public string? Detail { get; set; }
}
