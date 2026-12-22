using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Lookup;

namespace OwlAgents.Contracts.Lookups;

[DataContract]
public sealed class SyncLlmTypesRs
{
    [DataMember(Order = 1)] public int Inserted { get; set; }
    [DataMember(Order = 2)] public int Updated { get; set; }
    // Proveedores del payload que no existen en owl.AgentProviderType (no se auto-crean).
    [DataMember(Order = 3)] public List<string> UnknownProviders { get; set; } = new();
    // Catalogo completo tras el sync, para que el cliente repinte sin otra llamada.
    [DataMember(Order = 4)] public List<LlmTypeData> LlmTypes { get; set; } = new();
    // Modelos borrados por no venir ya en el CLI de su proveedor.
    [DataMember(Order = 5)] public int Deleted { get; set; }
    // Los que tampoco vienen pero se conservan por estar referenciados (owl.Agent / owl.AgentSession).
    [DataMember(Order = 6)] public int KeptInUse { get; set; }
}
