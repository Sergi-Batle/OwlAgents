using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class CreateAgentWorkspaceRq
{
    [DataMember(Order = 1)] public string? Name { get; set; }
    [DataMember(Order = 2)] public string? RootPath { get; set; }
    [DataMember(Order = 3)] public List<int> McpIds { get; set; } = [];
}

[DataContract]
public sealed class CreateAgentWorkspaceRs
{
    [DataMember(Order = 1)] public AgentWorkspaceData Data { get; set; } = new();
}

[DataContract]
public sealed class UpdateAgentWorkspaceRq
{
    [DataMember(Order = 1)] public string? Name { get; set; }
    [DataMember(Order = 2)] public string? RootPath { get; set; }
    [DataMember(Order = 3)] public List<int> McpIds { get; set; } = [];
}

[DataContract]
public sealed class UpdateAgentWorkspaceRs
{
    [DataMember(Order = 1)] public AgentWorkspaceData Data { get; set; } = new();
}
