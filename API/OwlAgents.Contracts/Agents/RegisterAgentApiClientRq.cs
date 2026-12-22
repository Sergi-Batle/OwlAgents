using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Alta/actualizacion de un consumidor de la API de agentes. Requiere Agents:AdminToken (mismo patron
// que el alta de maquinas). El token generado se devuelve UNA sola vez: en DB solo queda su hash.
[DataContract]
public sealed class RegisterAgentApiClientRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string AdminToken { get; set; } = "";
    [DataMember(Order = 2)] public string ClientId { get; set; } = "";
    [DataMember(Order = 3)] public string? Name { get; set; }
    // Propietario de las sesiones que cree este cliente. Vacio = el ClientId.
    [DataMember(Order = 4)] public string? OwnerUserId { get; set; }
    [DataMember(Order = 5)] public string? Scopes { get; set; }
    [DataMember(Order = 6)] public int RateLimitPerMinute { get; set; }
}

[DataContract]
public sealed class RegisterAgentApiClientRs
{
    [DataMember(Order = 1)] public string ClientId { get; set; } = "";
    [DataMember(Order = 2)] public string OwnerUserId { get; set; } = "";
    // Token en claro. No se puede volver a consultar.
    [DataMember(Order = 3)] public string ApiKey { get; set; } = "";
}
