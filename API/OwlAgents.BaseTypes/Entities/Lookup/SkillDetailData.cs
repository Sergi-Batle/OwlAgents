using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Lookup;

// Fila completa de owl.Skill, Value incluido. SkillData (el del listado) se queda sin Value a
// proposito: el markdown de cada skill pesa y viaja en la cache de arranque del escritorio.
[DataContract]
public sealed class SkillDetailData
{
    [DataMember(Order = 1)] public int SkillID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string? Description { get; set; }
    [DataMember(Order = 4)] public string? Value { get; set; }
    [DataMember(Order = 5)] public DateTime ModifiedDate { get; set; }
}
