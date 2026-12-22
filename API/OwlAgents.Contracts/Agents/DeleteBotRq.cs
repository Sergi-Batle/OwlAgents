using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class DeleteBotRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int BotID { get; set; }
}
