using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Prompt;

namespace OwlAgents.Contracts.Prompts;

[DataContract]
public sealed class GetPromptsRs
{
    [DataMember(Order = 1)] public List<PromptData> Prompts { get; set; } = new();
}
