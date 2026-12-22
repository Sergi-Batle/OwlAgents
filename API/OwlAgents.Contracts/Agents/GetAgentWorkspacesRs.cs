using System.Runtime.Serialization;
using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Contracts.Agents;

// Catalogo de workspaces donde el cliente puede arrancar sesiones (owl.AgentWorkspace).
[DataContract]
public sealed class GetAgentWorkspacesRs
{
    [DataMember(Order = 1)] public List<AgentWorkspaceData> Workspaces { get; set; } = [];
}
