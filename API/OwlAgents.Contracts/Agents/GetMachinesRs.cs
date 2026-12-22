using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetMachinesRs
{
    [DataMember(Order = 1)] public List<MachineData> Machines { get; set; } = [];
}
