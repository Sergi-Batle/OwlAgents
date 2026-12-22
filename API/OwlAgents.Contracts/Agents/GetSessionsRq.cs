using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Lista sesiones. MachineId vacio => todas las maquinas del usuario. IncludeCompleted incluye las
// terminadas (Completed/Stopped/Failed).
[DataContract]
public sealed class GetSessionsRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string? MachineId { get; set; }
    [DataMember(Order = 2)] public bool IncludeCompleted { get; set; }
    // If Limit is omitted, preserve the legacy unpaged response used by local runtime.
    [DataMember(Order = 3)] public int? Limit { get; set; }
    [DataMember(Order = 4)] public int Offset { get; set; }
    [DataMember(Order = 5)] public string? WorkspaceId { get; set; }
    [DataMember(Order = 6)] public bool OnlyUnassigned { get; set; }
    [DataMember(Order = 7)] public bool IncludeContent { get; set; } = true;
    // Solo las sesiones de ese grupo (mig. 118). Requiere Limit, como el resto de filtros.
    [DataMember(Order = 8)] public int? AgentsGroupID { get; set; }
}
