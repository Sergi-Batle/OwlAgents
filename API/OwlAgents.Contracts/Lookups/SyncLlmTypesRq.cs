using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Lookups;

// Un modelo descubierto en el CLI de su proveedor (OwlDesktop ejecuta los CLI en local, como git).
[DataContract]
public sealed class SyncLlmTypeItem
{
    // ProviderKey de owl.AgentProviderType (claude/codex/pi/grok). El proveedor NO se auto-crea.
    [DataMember(Order = 1)] public string ProviderKey { get; set; } = "";
    // Id nativo que recibe el runtime; es la clave del upsert junto al proveedor.
    [DataMember(Order = 2)] public string ModelId { get; set; } = "";
    // Label de UI; si viene vacio se usa el ModelId.
    [DataMember(Order = 3)] public string Name { get; set; } = "";
    // Csv de ids de thinking soportados (codex los da en supportedReasoningEfforts); null = sin dato.
    [DataMember(Order = 4)] public string? ThinkingOptions { get; set; }
}

[DataContract]
public sealed class SyncLlmTypesRq : OwlBaseRq
{
    [DataMember(Order = 1)] public List<SyncLlmTypeItem> Models { get; set; } = new();
}
