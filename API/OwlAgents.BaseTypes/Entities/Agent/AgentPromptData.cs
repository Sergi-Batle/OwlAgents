using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agent;

/// <summary>Asignacion de un prompt a una configuracion de agente.</summary>
[DataContract]
public sealed class AgentPromptData
{
    [DataMember(Order = 1)] public int AgentPromptID { get; set; }
    [DataMember(Order = 2)] public int AgentID { get; set; }
    [DataMember(Order = 3)] public int PromptID { get; set; }
    [DataMember(Order = 4)] public string PromptName { get; set; } = "";
}

