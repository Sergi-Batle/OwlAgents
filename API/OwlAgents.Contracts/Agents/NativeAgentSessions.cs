using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

// Sesion NATIVA del proveedor en el host (p.ej. un thread de `codex app-server`) que OwlCore todavia no
// gobierna. Sustituye a /api/codex/sessions/recent por una forma agnostica: el cliente no necesita
// saber que habla con Codex.
[DataContract]
public sealed class NativeAgentSessionData
{
    [DataMember(Order = 1)] public string Provider { get; set; } = "";
    [DataMember(Order = 2)] public string ExternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string? Title { get; set; }
    [DataMember(Order = 4)] public string Preview { get; set; } = "";
    [DataMember(Order = 5)] public string Cwd { get; set; } = "";
    [DataMember(Order = 6)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 7)] public DateTime UpdatedAt { get; set; }
    [DataMember(Order = 8)] public string Status { get; set; } = "";
    // True si ya existe una owl.AgentSession para ese id externo (no hace falta importarla).
    [DataMember(Order = 9)] public bool Imported { get; set; }
}

[DataContract]
public sealed class GetNativeAgentSessionsRs
{
    [DataMember(Order = 1)] public List<NativeAgentSessionData> Sessions { get; set; } = [];
    // Proveedores consultados; los que no soportan listado nativo no aparecen.
    [DataMember(Order = 2)] public List<string> Providers { get; set; } = [];
}

// Adopta una sesion nativa existente como owl.AgentSession para poder gobernarla con la API generica
// (send/stop/output/file-changes) en vez de con rutas especificas del proveedor.
[DataContract]
public sealed class ImportAgentSessionRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string Provider { get; set; } = "";
    [DataMember(Order = 2)] public string ExternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string MachineId { get; set; } = "";
    // Ruta de trabajo declarada por el proveedor; si viene vacia se usa la que reporte el propio CLI.
    [DataMember(Order = 4)] public string? Repo { get; set; }
    [DataMember(Order = 5)] public string? Title { get; set; }
    [DataMember(Order = 6)] public string? ExternalRefType { get; set; }
    [DataMember(Order = 7)] public string? ExternalRefId { get; set; }
}

[DataContract]
public sealed class ImportAgentSessionRs
{
    [DataMember(Order = 1)] public AgentSessionData Session { get; set; } = new();
    // False si la sesion ya estaba importada (idempotente).
    [DataMember(Order = 2)] public bool Created { get; set; }
}
