using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Capacidades declaradas por cada proveedor registrado (IAgentProvider.Capabilities). Sustituye a las
// reglas que los clientes llevaban cableadas (niveles de thinking por CLI, imagenes, compactacion...).
[DataContract]
public sealed class GetAgentProviderCapabilitiesRs
{
    [DataMember(Order = 1)] public List<AgentProviderCapabilitiesData> Providers { get; set; } = [];
}

[DataContract]
public sealed class AgentProviderCapabilitiesData
{
    [DataMember(Order = 1)] public string ProviderKey { get; set; } = "";
    [DataMember(Order = 2)] public List<string> Aliases { get; set; } = [];
    [DataMember(Order = 3)] public bool SupportsResume { get; set; }
    [DataMember(Order = 4)] public bool SupportsSteering { get; set; }
    [DataMember(Order = 5)] public bool SupportsFileChanges { get; set; }
    [DataMember(Order = 6)] public bool SupportsUsageReporting { get; set; }
    [DataMember(Order = 7)] public bool SupportsImages { get; set; }
    [DataMember(Order = 8)] public bool SupportsFollowUp { get; set; }
    [DataMember(Order = 9)] public bool SupportsManualCompaction { get; set; }
    [DataMember(Order = 10)] public bool SupportsSessionListing { get; set; }
    [DataMember(Order = 11)] public List<string> ThinkingLevels { get; set; } = [];
    [DataMember(Order = 12)] public string? ThinkingNote { get; set; }
}
