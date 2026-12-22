using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Consumidor de la API de agentes (owl.AgentApiClient, mig. 027). El token en claro solo existe en el
// momento del alta: aqui viaja el hash. OwnerUserId es el dueño de las sesiones que cree este cliente.
[DataContract]
public sealed class AgentApiClientData
{
    [DataMember(Order = 1)] public string ClientId { get; set; } = "";
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string OwnerUserId { get; set; } = "";
    // Lista separada por comas; vacio = todos los scopes.
    [DataMember(Order = 4)] public string? Scopes { get; set; }
    [DataMember(Order = 5)] public int RateLimitPerMinute { get; set; }
    [DataMember(Order = 6)] public bool IsEnabled { get; set; } = true;
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 8)] public DateTime? LastSeenAt { get; set; }
}
