using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Suscripcion HTTP saliente a eventos de sesion (owl.AgentWebhook, mig. 028). Sustituto generico del
// push FCM, que solo servia a la app movil Owl.
[DataContract]
public sealed class AgentWebhookData
{
    [DataMember(Order = 1)] public string WebhookId { get; set; } = "";
    // NULL = global (todas las sesiones); si viene, solo las de ese propietario.
    [DataMember(Order = 2)] public string? OwnerUserId { get; set; }
    [DataMember(Order = 3)] public string Url { get; set; } = "";
    // Secreto de firma HMAC-SHA256. No se expone por la API.
    [DataMember(Order = 4)] public string Secret { get; set; } = "";
    // Lista separada por comas; vacio = todos los eventos.
    [DataMember(Order = 5)] public string? Events { get; set; }
    [DataMember(Order = 6)] public bool IsEnabled { get; set; } = true;
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 8)] public DateTime? LastAttemptAt { get; set; }
    [DataMember(Order = 9)] public int? LastStatus { get; set; }
    [DataMember(Order = 10)] public string? LastError { get; set; }
}
