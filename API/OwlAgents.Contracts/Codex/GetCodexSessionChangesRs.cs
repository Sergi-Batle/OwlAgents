using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Codex;

/// <summary>
/// Delta de un hilo Codex respecto a un cursor opaco. <see cref="Session"/> solo contiene
/// metadatos. <see cref="Messages"/> se anexa, sustituye desde <see cref="ReplaceFromMessageId"/>
/// o reemplaza por completo cuando <see cref="Reset"/> es true.
/// </summary>
[DataContract]
public sealed class GetCodexSessionChangesRs
{
    [DataMember(Order = 1)] public CodexSessionDetailData Session { get; set; } = new();
    [DataMember(Order = 2)] public string Cursor { get; set; } = "";

    // Cursor inexistente o invalido: el consumidor debe descartar su estado y usar Messages.
    [DataMember(Order = 3)] public bool Reset { get; set; }

    // Si tiene valor, elimina ese mensaje y los posteriores antes de fusionar Messages.
    [DataMember(Order = 4)] public string? ReplaceFromMessageId { get; set; }

    // Snapshot completo (Reset), mensajes añadidos o cola reemplazada desde el identificador.
    [DataMember(Order = 5)] public List<CodexChatMessageData> Messages { get; set; } = [];
}
