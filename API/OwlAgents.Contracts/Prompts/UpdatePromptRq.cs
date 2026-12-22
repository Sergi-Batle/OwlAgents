using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Prompts;

// Actualiza el nombre y el texto de un prompt.
[DataContract]
public sealed class UpdatePromptRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int PromptID { get; set; }
    [DataMember(Order = 2)] public string Value { get; set; } = "";
    [DataMember(Order = 3)] public string Name { get; set; } = "";
}
