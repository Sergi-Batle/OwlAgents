using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Prompts;

[DataContract]
public sealed class DeletePromptRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int PromptID { get; set; }
}
