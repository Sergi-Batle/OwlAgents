using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Contracts.Agents;

// Mensaje IDENTIFICADO entre agentes (mig. 118): el remitente es una sesion Owl y lo demuestra con su
// credencial de sesion. Lo que no trae credencial es un mensaje del propietario y va por
// sessions/send, como siempre. Reglas:
//  - SenderInternalSessionId + SenderToken obligatorios; un token que no es de esa sesion se rechaza
//    (SENDER_IDENTITY_INVALID) en vez de degradar a mensaje anonimo.
//  - Remitente y destinatario: mismo propietario y mismo grupo, y la MessagePolicy del grupo lo admite.
//  - Destinatario: InternalSessionId, o ReplyHandle (responde al remitente del mensaje recibido).
//  - Nunca reanuda ni arranca: un destinatario terminal o desconocido da RECIPIENT_NOT_ACTIVE.
//  - Entrega: Idle = turno; activo = followUp (en cola, no interrumpe) o steer si se pide y el
//    proveedor lo admite.
//  - Bucles: tope de saltos por cadena de respuestas y de mensajes por minuto y remitente.
[DataContract]
public sealed class SendAgentMessageRq
{
    [DataMember(Order = 1)] public string? InternalSessionId { get; set; }
    [DataMember(Order = 2)] public string Message { get; set; } = "";
    [DataMember(Order = 3)] public string? IdempotencyKey { get; set; }
    // auto | turn | steer | followUp.
    [DataMember(Order = 4)] public string? Kind { get; set; }
    [DataMember(Order = 5)] public List<AgentInputItemData>? Input { get; set; }
    [DataMember(Order = 6)] public string SenderInternalSessionId { get; set; } = "";
    [DataMember(Order = 7)] public string SenderToken { get; set; } = "";
    [DataMember(Order = 8)] public string? ReplyHandle { get; set; }
}

[DataContract]
public sealed class SendAgentMessageRs
{
    [DataMember(Order = 1)] public string MessageId { get; set; } = "";
    [DataMember(Order = 2)] public string RecipientInternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string SenderInternalSessionId { get; set; } = "";
    [DataMember(Order = 4)] public int AgentsGroupID { get; set; }
    // turn | steer | followUp: como se entrego de verdad.
    [DataMember(Order = 5)] public string Delivery { get; set; } = "";
    [DataMember(Order = 6)] public int Hop { get; set; }
    [DataMember(Order = 7)] public int MaxHops { get; set; }
    // Mensaje al que responde (si vino con ReplyHandle).
    [DataMember(Order = 8)] public string? InReplyToMessageId { get; set; }
    // Burbuja del mensaje en la salida del destinatario: sirve de ancla para esperar su respuesta.
    [DataMember(Order = 9)] public string TurnRef { get; set; } = "";
    [DataMember(Order = 10)] public long RecipientLastSeq { get; set; }
    [DataMember(Order = 11)] public SessionStatus RecipientStatus { get; set; }
    // false = replay idempotente: la burbuja ya existia y no se duplico.
    [DataMember(Order = 12)] public bool Created { get; set; }
    // Cursor anterior al envio. Permite esperar sin perder respuestas inmediatas, incluso al responder
    // solo mediante ReplyHandle, cuando el cliente aun desconocia la sesion destinataria.
    [DataMember(Order = 13)] public long RecipientBeforeSeq { get; set; }
}
