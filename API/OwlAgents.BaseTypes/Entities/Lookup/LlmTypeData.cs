using System.Runtime.Serialization;

namespace OwlAgents.BaseTypes.Entities.Lookup;

// Columnas de owl.LlmType (modelo LLM por proveedor de agente). ProviderKey viene del JOIN con
// owl.AgentProviderType: es el valor CLI del proveedor, lo usa Business al montar el comando.
[DataContract]
public sealed class LlmTypeData
{
    [DataMember(Order = 1)] public int LlmTypeID { get; set; }
    [DataMember(Order = 2)] public int AgentProviderTypeID { get; set; }
    [DataMember(Order = 3)] public string Name { get; set; } = "";
    [DataMember(Order = 4)] public string ProviderKey { get; set; } = "";
    // Id de modelo ejecutable (claude --model / codex thread.model / pi --model provider/id);
    // Name es solo label de UI. Null => sin modelo explicito. (Los nombres reflejan el runtime directo.)
    [DataMember(Order = 5)] public string? ModelId { get; set; }
    // Ids de thinking que acepta este modelo, csv (migs. 013/016). Null => los clientes usan su
    // fallback por proveedor.
    [DataMember(Order = 6)] public string? ThinkingOptions { get; set; }
}
