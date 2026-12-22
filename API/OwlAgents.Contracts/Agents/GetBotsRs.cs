using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetBotsRs
{
    [DataMember(Order = 1)] public List<BotData> Bots { get; set; } = [];
}
