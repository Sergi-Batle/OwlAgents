using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Prompts;

// Lista la biblioteca entera de prompts.
[DataContract]
public sealed class GetPromptsRq : OwlBaseRq
{
}
