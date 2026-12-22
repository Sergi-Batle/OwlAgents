using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Raiz permitida para arrancar sesiones de agente (owl.AgentWorkspace, mig. 026). Sustituye a las rutas
// libres de StartSessionRq.Repo: el cliente elige un WorkspaceId del catalogo y, como mucho, una subruta
// dentro de RootPath.
[DataContract]
public sealed class AgentWorkspaceData
{
    [DataMember(Order = 1)] public string WorkspaceId { get; set; } = "";
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string RootPath { get; set; } = "";
    // Lista separada por comas; vacio = los permitidos globalmente (Agents:AllowedProviders).
    [DataMember(Order = 4)] public string? AllowedProviders { get; set; }
    // 0 = sin limite propio de sesiones activas.
    [DataMember(Order = 5)] public int MaxConcurrentSessions { get; set; }
    [DataMember(Order = 6)] public bool IsEnabled { get; set; } = true;
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 8)] public List<int> McpIds { get; set; } = [];
}
