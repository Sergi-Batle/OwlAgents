using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

// Fila de owl.AgentsGroup (mig. 118): contenedor reutilizable de sesiones que cooperan, siempre de un
// unico propietario. Las sesiones apuntan a el por AgentSession.AgentsGroupID.
[DataContract]
public sealed class AgentsGroupData
{
    [DataMember(Order = 1)] public int AgentsGroupID { get; set; }
    [DataMember(Order = 2)] public string OwnerUserId { get; set; } = "";
    [DataMember(Order = 3)] public string Name { get; set; } = "";
    [DataMember(Order = 4)] public string? Description { get; set; }
    // group | tree | none (AgentsGroupMessagePolicies).
    [DataMember(Order = 5)] public string MessagePolicy { get; set; } = AgentsGroupMessagePolicies.Group;
    // Etiquetas libres del propietario serializadas como JSON (objeto string->string).
    [DataMember(Order = 6)] public string? Metadata { get; set; }
    [DataMember(Order = 7)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 8)] public DateTime UpdatedAt { get; set; }
    // Sesiones del grupo (todas, terminales incluidas). Solo se rellena en listados y lecturas.
    [DataMember(Order = 9)] public int SessionCount { get; set; }
    [DataMember(Order = 10)] public int ActiveSessionCount { get; set; }
}

// Quien puede mandar mensajes identificados (remitente = sesion) dentro de un grupo. El propietario
// (coordinador externo, OwlDesktop) manda siempre, como hasta ahora.
public static class AgentsGroupMessagePolicies
{
    // Cualquier miembro a cualquier miembro del mismo grupo.
    public const string Group = "group";
    // Solo padre <-> hijo y hermanos (mismo padre, o ambas raices del grupo).
    public const string Tree = "tree";
    // Ningun mensaje entre agentes.
    public const string None = "none";

    public static readonly IReadOnlyList<string> All = [Group, Tree, None];

    public static string? Normalize(string? value)
    {
        var normalized = (value ?? "").Trim().ToLowerInvariant();
        return All.Contains(normalized) ? normalized : null;
    }
}
