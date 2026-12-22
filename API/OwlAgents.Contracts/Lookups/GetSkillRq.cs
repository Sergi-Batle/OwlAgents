using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetSkillRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int SkillID { get; set; }
}
