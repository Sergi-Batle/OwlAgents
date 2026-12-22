using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agent;

/// <summary>
/// Preset de arranque de sesion persistido en owl.AgentSessionConfig (mig. 111): el agente con el
/// que arrancar y, opcionalmente, el prompt y el estado de ticket a los que va atado.
/// La fila viaja con los nombres resueltos para que el cliente pueda listarla sin encadenar
/// lecturas del catalogo. Un preset cuyo prompt o estado ya no existan se lista igual, con el
/// nombre vacio: el id se conserva y quien lo use decide que hacer.
/// </summary>
[DataContract]
public sealed class AgentSessionConfigData
{
    [DataMember(Order = 1)] public int AgentSessionConfigID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public int AgentID { get; set; }
    [DataMember(Order = 4)] public string AgentName { get; set; } = "";
    [DataMember(Order = 5)] public int? PromptID { get; set; }
    [DataMember(Order = 6)] public string? PromptName { get; set; }

    /// <summary>
    /// Estado de ticket al que se ata el preset. Es el id de owl.TicketStatus, tabla de the issue tracker:
    /// viaja sin FK, igual que AgentSession.ExternalRefId.
    /// </summary>
    [DataMember(Order = 7)] public int? TicketStatusID { get; set; }
    [DataMember(Order = 8)] public string? TicketStatusName { get; set; }

    /// <summary>
    /// Marca el preset como "de desarrollo" (mig. 112): las sesiones que arranque se usan en la
    /// parte the issue tracker. Es solo una etiqueta, OwlAgents no cambia de comportamiento por ella.
    /// </summary>
    [DataMember(Order = 9)] public bool IsDevSession { get; set; }
    [DataMember(Order = 10)] public DateTime CreateDate { get; set; }
    [DataMember(Order = 11)] public DateTime ModifiedDate { get; set; }
}
