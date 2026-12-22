using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Lookup;

/// <summary>
/// Fila de owl.TicketStatus. Es catalogo de the issue tracker: este lado solo lo lee, para poder ofrecer los
/// estados en los presets de sesion (owl.AgentSessionConfig). Ni se crea ni se borra desde aqui.
/// </summary>
[DataContract]
public sealed class TicketStatusData
{
    [DataMember(Order = 1)] public int TicketStatusID { get; set; }
    [DataMember(Order = 2)] public string Value { get; set; } = "";
}
