using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Continuacion: envia un mensaje a una sesion existente (steer si hay turno activo, turno nuevo si idle).
[DataContract]
public sealed class SendSessionMessageRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string Message { get; set; } = "";
    [DataMember(Order = 3)] public string? IdempotencyKey { get; set; }
    // auto | turn | steer | followUp. Auto selecciona segun estado y capabilities.
    [DataMember(Order = 4)] public string? Kind { get; set; }
    [DataMember(Order = 5)] public List<AgentInputItemData>? Input { get; set; }
    // Sesiones de grupo (mig. 118): anade al mensaje que recibe el runtime el bloque de contexto de la
    // sesion (su id, grupo, padre y su credencial). Para sesiones adoptadas en un grupo despues de
    // arrancar. La burbuja persistida no lo lleva. Sin grupo se ignora.
    [DataMember(Order = 6)] public bool IncludeSessionContext { get; set; }
}
