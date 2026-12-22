using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AddAgentConfigRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int LlmTypeID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public List<int> PromptIDs { get; set; } = [];
    [DataMember(Order = 4)] public string? Description { get; set; }

    /// <summary>Nivel de thinking con el que arranca el agente. Vacio = sin configurar.</summary>
    [DataMember(Order = 5)] public string? DefaultThinking { get; set; }
}
