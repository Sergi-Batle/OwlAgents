using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetSkillsRs
{
    [DataMember(Order = 1)] public List<SkillData> Skills { get; set; } = new();
}
