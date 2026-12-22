using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Lookup;

// Columnas 1-1 de owl.AgentProviderType. Name = etiqueta de UI ('claude'); ProviderKey = clave de
// routing hacia el manager directo ('claude'/'codex'/'pi'). (Los nombres reflejan el runtime directo.)
[DataContract]
public sealed class AgentProviderTypeData
{
    [DataMember(Order = 1)] public int AgentProviderTypeID { get; set; }
    [DataMember(Order = 2)] public string Name { get; set; } = "";
    [DataMember(Order = 3)] public string ProviderKey { get; set; } = "";
}
