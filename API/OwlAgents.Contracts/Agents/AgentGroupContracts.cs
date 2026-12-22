using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Contracts.Agents;

// Grupos de agentes y jerarquia entre sesiones (mig. 118). Un grupo es un contenedor reutilizable del
// propietario; una sesion puede tener padre (mismo propietario y mismo grupo). Rol y capacidades son
// descriptivos: ayudan a coordinar, no autorizan nada. Ver AGENTS_API.md, "Grupos de agentes".

// Crear un grupo. El nombre es unico por propietario: repetirlo REUTILIZA el existente (Created=false)
// sin tocar sus datos, para que un coordinador que reintenta no duplique equipos.
[DataContract]
public sealed class CreateAgentsGroupRq
{
    [DataMember(Order = 1)] public string Name { get; set; } = "";
    [DataMember(Order = 2)] public string? Description { get; set; }
    // group (defecto) | tree | none. Ver AgentsGroupMessagePolicies.
    [DataMember(Order = 3)] public string? MessagePolicy { get; set; }
    [DataMember(Order = 4)] public Dictionary<string, string>? Metadata { get; set; }
}

[DataContract]
public sealed class AgentsGroupRs
{
    [DataMember(Order = 1)] public AgentsGroupData Group { get; set; } = new();
    // false = ya existia un grupo con ese nombre y se devolvio tal cual.
    [DataMember(Order = 2)] public bool Created { get; set; }
}

// Edicion parcial: lo omitido (null) conserva lo guardado. Clear* vacia los campos opcionales.
[DataContract]
public sealed class UpdateAgentsGroupRq
{
    [DataMember(Order = 1)] public int AgentsGroupID { get; set; }
    [DataMember(Order = 2)] public string? Name { get; set; }
    [DataMember(Order = 3)] public string? Description { get; set; }
    [DataMember(Order = 4)] public bool ClearDescription { get; set; }
    [DataMember(Order = 5)] public string? MessagePolicy { get; set; }
    // Sustituye el diccionario entero (no fusiona).
    [DataMember(Order = 6)] public Dictionary<string, string>? Metadata { get; set; }
    [DataMember(Order = 7)] public bool ClearMetadata { get; set; }
}

[DataContract]
public sealed class GetAgentsGroupsRq
{
    // Subcadena literal del nombre (sin comodines).
    [DataMember(Order = 1)] public string? NameContains { get; set; }
    [DataMember(Order = 2)] public int Offset { get; set; }
    // 1..200, defecto 50.
    [DataMember(Order = 3)] public int? Limit { get; set; }
}

[DataContract]
public sealed class GetAgentsGroupsRs
{
    [DataMember(Order = 1)] public List<AgentsGroupData> Groups { get; set; } = [];
    [DataMember(Order = 2)] public int Total { get; set; }
}

[DataContract]
public sealed class GetAgentsGroupRq
{
    [DataMember(Order = 1)] public int AgentsGroupID { get; set; }
}

// Solo grupos sin sesiones: las sesiones historicas conservan su grupo.
[DataContract]
public sealed class DeleteAgentsGroupRq
{
    [DataMember(Order = 1)] public int AgentsGroupID { get; set; }
}

// Cambia la pertenencia de una sesion YA existente (adoptar una sesion legacy en un grupo, colgarla de
// un padre, cambiar su rol). Convencion: null conserva; "" (o lista vacia) borra.
//  - AgentsGroupID: mueve la sesion a ese grupo. No se puede si tiene hijos o un padre de otro grupo.
//  - LeaveGroup: la saca de su grupo (sin padre ni hijos).
//  - ParentInternalSessionId: "" la deja raiz; un id la cuelga de ese padre (mismo grupo, sin ciclos).
[DataContract]
public sealed class UpdateSessionMembershipRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public int? AgentsGroupID { get; set; }
    [DataMember(Order = 3)] public bool LeaveGroup { get; set; }
    [DataMember(Order = 4)] public string? ParentInternalSessionId { get; set; }
    [DataMember(Order = 5)] public string? AgentRole { get; set; }
    [DataMember(Order = 6)] public List<string>? AgentCapabilities { get; set; }
}

[DataContract]
public sealed class UpdateSessionMembershipRs
{
    [DataMember(Order = 1)] public AgentSessionData Session { get; set; } = new();
}

// Contexto de cooperacion visto desde una sesion (self) o desde el grupo entero (coordinador).
//  - InternalSessionId (+ SessionToken opcional): perspectiva de esa sesion. Con token valido
//    IdentityVerified=true; sin token es la vista del propietario sobre esa sesion.
//  - AgentsGroupID sin sesion: vista del coordinador (grupo + arbol), sin self/parent/children.
[DataContract]
public sealed class GetAgentGroupContextRq
{
    [DataMember(Order = 1)] public string? InternalSessionId { get; set; }
    [DataMember(Order = 2)] public string? SessionToken { get; set; }
    [DataMember(Order = 3)] public int? AgentsGroupID { get; set; }
    // false = el roster omite las sesiones terminales (padre e hijos directos se devuelven igual).
    [DataMember(Order = 4)] public bool IncludeCompleted { get; set; } = true;
    // Tope del roster (1..500, defecto 200).
    [DataMember(Order = 5)] public int? MaxMembers { get; set; }
}

[DataContract]
public sealed class AgentGroupMemberData
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string? ParentInternalSessionId { get; set; }
    [DataMember(Order = 3)] public string? AgentRole { get; set; }
    [DataMember(Order = 4)] public List<string> AgentCapabilities { get; set; } = [];
    [DataMember(Order = 5)] public string Provider { get; set; } = "";
    [DataMember(Order = 6)] public SessionStatus Status { get; set; }
    [DataMember(Order = 7)] public string? Title { get; set; }
    [DataMember(Order = 8)] public string? WorkspaceId { get; set; }
    [DataMember(Order = 9)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 10)] public DateTime? EndedAt { get; set; }
    [DataMember(Order = 11)] public long LastSeq { get; set; }
    // 0 = raiz del grupo. Relativa al roster devuelto.
    [DataMember(Order = 12)] public int Depth { get; set; }
    [DataMember(Order = 13)] public int ChildCount { get; set; }
    // self | parent | child | sibling | member (respecto a la sesion pedida; member sin perspectiva).
    [DataMember(Order = 14)] public string Relation { get; set; } = "member";
    // Solo con perspectiva: la politica del grupo permite a self mandarle un mensaje identificado.
    [DataMember(Order = 15)] public bool? CanMessage { get; set; }
    // Acepta mensajes entre agentes ahora (no terminal ni desconocida). Un mensaje nunca la reanuda.
    [DataMember(Order = 16)] public bool Reachable { get; set; }
}

[DataContract]
public sealed class GetAgentGroupContextRs
{
    [DataMember(Order = 1)] public AgentsGroupData? Group { get; set; }
    [DataMember(Order = 2)] public AgentGroupMemberData? Self { get; set; }
    // true solo si la peticion trajo el SessionToken de Self.
    [DataMember(Order = 3)] public bool IdentityVerified { get; set; }
    [DataMember(Order = 4)] public AgentGroupMemberData? Parent { get; set; }
    [DataMember(Order = 5)] public List<AgentGroupMemberData> Children { get; set; } = [];
    [DataMember(Order = 6)] public List<AgentGroupMemberData> Siblings { get; set; } = [];
    // Miembros en orden de arbol (preorden: cada padre seguido de sus hijos).
    [DataMember(Order = 7)] public List<AgentGroupMemberData> Roster { get; set; } = [];
    [DataMember(Order = 8)] public int RosterTotal { get; set; }
    [DataMember(Order = 9)] public bool RosterTruncated { get; set; }
    // rol -> sesiones y capacidad -> sesiones del roster, para encontrar a quien pedir algo.
    [DataMember(Order = 10)] public Dictionary<string, List<string>> Roles { get; set; } = [];
    [DataMember(Order = 11)] public Dictionary<string, List<string>> Capabilities { get; set; } = [];
    [DataMember(Order = 12)] public string? MessagePolicy { get; set; }
}
