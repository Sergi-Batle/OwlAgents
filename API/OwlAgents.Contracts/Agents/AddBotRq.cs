using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AddBotRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string? Name { get; set; }
    [DataMember(Order = 2)] public int? AgentID { get; set; }
    [DataMember(Order = 3)] public int BotShapeTypeID { get; set; }
    [DataMember(Order = 4)] public int? SkillID { get; set; }
    [DataMember(Order = 5)] public string? Color { get; set; }
}
