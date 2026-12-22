using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Lookup;

// Columnas 1-1 de owl.Skill.
[DataContract]
public sealed class SkillData
{
    [DataMember(Order = 1)] public int SkillID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string? Description { get; set; }
}
