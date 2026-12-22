using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Los campos opcionales se escriben tal cual: enviarlos a null quita el valor anterior.
[DataContract]
public sealed class UpdateBotRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int BotID { get; set; }
    [DataMember(Order = 2)] public string? Name { get; set; }
    [DataMember(Order = 3)] public int? AgentID { get; set; }
    [DataMember(Order = 4)] public int BotShapeTypeID { get; set; }
    [DataMember(Order = 5)] public int? SkillID { get; set; }
    [DataMember(Order = 6)] public string? Color { get; set; }
}
