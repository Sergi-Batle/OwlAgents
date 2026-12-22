using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetLlmTypesRs
{
    [DataMember(Order = 1)] public List<LlmTypeData> LlmTypes { get; set; } = new();
}
