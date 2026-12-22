using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agent;

// Avatar persistido en owl.Bot, con los nombres de sus referencias para el listado y la cache.
[DataContract]
public sealed class BotData
{
    [DataMember(Order = 1)] public int BotID { get; set; }
    [DataMember(Order = 2)] public string? Name { get; set; }
    [DataMember(Order = 3)] public int? AgentID { get; set; }
    [DataMember(Order = 4)] public string? AgentName { get; set; }
    [DataMember(Order = 5)] public int BotShapeTypeID { get; set; }
    [DataMember(Order = 6)] public string ShapeName { get; set; } = "";
    [DataMember(Order = 7)] public int? SkillID { get; set; }
    [DataMember(Order = 8)] public string? SkillName { get; set; }
    [DataMember(Order = 9)] public string? Color { get; set; }
}
