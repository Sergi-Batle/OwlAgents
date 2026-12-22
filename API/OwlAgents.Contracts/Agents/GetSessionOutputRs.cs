using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class GetSessionOutputRs
{
    [DataMember(Order = 1)] public List<SessionOutputData> Output { get; set; } = [];
    [DataMember(Order = 2)] public long LastSeq { get; set; }
    [DataMember(Order = 3)] public SessionUsageData? UsageSummary { get; set; }
    // El estado vivo se devuelve junto con el delta de salida: el cliente no debe pedir la
    // coleccion completa de sesiones solo para conocer el estado de esta sesion.
    [DataMember(Order = 4)] public AgentSessionData? Session { get; set; }
    // Opcional. No cambia Status (0..7). Un cliente viejo ignora estos campos.
    [DataMember(Order = 5)] public bool WaitingForInput { get; set; }
    [DataMember(Order = 6)] public List<AgentQuestionData> PendingQuestions { get; set; } = [];
}
