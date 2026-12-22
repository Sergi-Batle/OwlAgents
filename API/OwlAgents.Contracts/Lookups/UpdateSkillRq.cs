using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Lookups;

// Edicion de una skill de owl.Skill. Name no es editable: es la identidad de la skill y la de sus
// carpetas en el vault (Skills/<name> y los tres mirrors), que esta API no toca.
[DataContract]
public sealed class UpdateSkillRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int SkillID { get; set; }
    [DataMember(Order = 2)] public string? Description { get; set; }
    [DataMember(Order = 3)] public string? Value { get; set; }
}
