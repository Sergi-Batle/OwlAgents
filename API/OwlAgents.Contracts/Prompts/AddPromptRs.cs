using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Prompt;

namespace OwlAgents.Contracts.Prompts;

[DataContract]
public sealed class AddPromptRs
{
    [DataMember(Order = 1)] public PromptData Data { get; set; } = new();
}
