using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agent;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class UpdateBotRs
{
    [DataMember(Order = 1)] public BotData Data { get; set; } = new();
}
