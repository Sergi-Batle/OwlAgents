using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetTicketStatusesRs
{
    [DataMember(Order = 1)] public List<TicketStatusData> TicketStatuses { get; set; } = [];
}
