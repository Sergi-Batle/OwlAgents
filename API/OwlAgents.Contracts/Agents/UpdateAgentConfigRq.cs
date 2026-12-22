using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class UpdateAgentConfigRq : OwlBaseRq
{
    [DataMember(Order = 1)] public int AgentConfigID { get; set; }
    [DataMember(Order = 2)] public int LlmTypeID { get; set; }
    [DataMember(Order = 3)] public string Name { get; set; } = "";
    [DataMember(Order = 4)] public string? Description { get; set; }

    /// <summary>Nivel de thinking del agente. Se escribe tal cual: omitirlo lo borra.</summary>
    [DataMember(Order = 5)] public string? DefaultThinking { get; set; }
}
