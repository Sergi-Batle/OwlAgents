using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Columnas publicas de owl.AgentMachine (una PC de desarrollo registrada que corre un runtime de agentes).
// El hash del token de maquina NO viaja en esta entidad: vive solo en la capa de datos.
[DataContract]
public sealed class MachineData
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public string OwnerUserId { get; set; } = "";
    [DataMember(Order = 3)] public string DisplayName { get; set; } = "";
    [DataMember(Order = 4)] public bool IsOnline { get; set; }
    [DataMember(Order = 5)] public bool RuntimeAvailable { get; set; }
    [DataMember(Order = 6)] public DateTime? LastSeenAt { get; set; }
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
}
