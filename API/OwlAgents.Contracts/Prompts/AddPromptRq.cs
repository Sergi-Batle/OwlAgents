using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Prompts;

// Crea un prompt: nombre + texto.
[DataContract]
public sealed class AddPromptRq : OwlBaseRq
{
    [DataMember(Order = 1)] public string Value { get; set; } = "";
    [DataMember(Order = 2)] public string Name { get; set; } = "";
}
