using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// El MachineToken se devuelve UNA sola vez (el backend solo persiste su hash). El bridge lo guarda
// via DPAPI en el PC.
[DataContract]
public sealed class RegisterMachineRs
{
    [DataMember(Order = 1)] public string MachineId { get; set; } = "";
    [DataMember(Order = 2)] public string MachineToken { get; set; } = "";
}
