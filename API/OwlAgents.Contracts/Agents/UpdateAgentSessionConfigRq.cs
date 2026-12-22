using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// PromptID y TicketStatusID se escriben tal cual, sin COALESCE: omitirlos los borra, y esa es la
// unica forma de poder quitarlos. El cliente reenvia el valor actual en cada guardado.
[DataContract]
public sealed class UpdateAgentSessionConfigRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentSessionConfigID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public int AgentID { get; set; }
    [DataMember(Order = 4)] public int? PromptID { get; set; }
    [DataMember(Order = 5)] public int? TicketStatusID { get; set; }

    /// <summary>
    /// Preset de desarrollo. Aqui si es nullable y omitirlo conserva el valor guardado: la marca
    /// solo la edita the desktop client, y un guardado desde OwlDesktop no debe borrarla.
    /// </summary>
    [DataMember(Order = 6)] public bool? IsDevSession { get; set; }
}
