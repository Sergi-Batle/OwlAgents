using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetAgentProvidersRs
{
    [DataMember(Order = 1)] public List<AgentProviderTypeData> AgentProviders { get; set; } = new();
}
