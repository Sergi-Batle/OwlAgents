using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Cambia modelo, thinking y/o modo de permisos de una sesion viva. El proveedor no se puede
// cambiar: el LlmType debe pertenecer al mismo AgentProvider que la sesion (session.Provider).
// Aplica en el siguiente turno/respawn.
[DataContract]
public sealed class UpdateSessionModelRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public int LlmTypeID { get; set; }
    // Null = conservar el thinking actual; vacio no es valido.
    [DataMember(Order = 3)] public string? Thinking { get; set; }
}
