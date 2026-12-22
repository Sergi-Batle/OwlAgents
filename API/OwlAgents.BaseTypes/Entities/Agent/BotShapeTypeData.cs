using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agent;

[DataContract]
public sealed class BotShapeTypeData
{
    [DataMember(Order = 1)] public int BotShapeTypeID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
}
