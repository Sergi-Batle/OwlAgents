using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class GetLlmTypesRq : OwlBaseRq
{
    // Filtro opcional por proveedor; null => todos los modelos.
    [DataMember(Order = 1)] public int? AgentProviderTypeID { get; set; }
}
