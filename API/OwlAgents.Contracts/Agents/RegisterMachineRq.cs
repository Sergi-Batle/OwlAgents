using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Aprovisiona (o re-emite el token de) una maquina. Requiere AdminToken (AgentRuntimeOptions.AdminToken).
[DataContract]
public sealed class RegisterMachineRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public string DisplayName { get; set; } = "";
    [DataMember(Order = 3)] public string AdminToken { get; set; } = "";
}
