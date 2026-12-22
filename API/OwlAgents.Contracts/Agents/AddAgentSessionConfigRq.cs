using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AddAgentSessionConfigRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string Name { get; set; } = "";
    [DataMember(Order = 2)] public int AgentID { get; set; }

    /// <summary>Prompt del preset. Vacio = sin prompt.</summary>
    [DataMember(Order = 3)] public int? PromptID { get; set; }

    /// <summary>Estado de ticket al que se ata el preset. Vacio = sin estado.</summary>
    [DataMember(Order = 4)] public int? TicketStatusID { get; set; }

    /// <summary>Preset de desarrollo: sus sesiones se usan en la parte the issue tracker. Por defecto no.</summary>
    [DataMember(Order = 5)] public bool IsDevSession { get; set; }
}
