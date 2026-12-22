using OwlAgents.Core.Models;

namespace OwlAgents.Core.Services;

public sealed partial class OwlAgentService
{
    public Task<GetProviderLimitsRs> GetProviderLimitsAsync(string? provider, string? machineId,
        CancellationToken cancellationToken)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(provider)) query.Add("provider=" + Uri.EscapeDataString(provider.Trim()));
        if (!string.IsNullOrWhiteSpace(machineId)) query.Add("machineId=" + Uri.EscapeDataString(machineId.Trim()));
        return api.GetAsync<GetProviderLimitsRs>($"{Agents}/providers/limits" +
            (query.Count == 0 ? "" : "?" + string.Join("&", query)), cancellationToken);
    }

    public Task<GetAgentCapacityRs> GetCapacityAsync(string? workspaceId, string? machineId,
        bool includeCompleted, int limit, int offset, bool onlyUnassigned, CancellationToken cancellationToken)
    {
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        if (offset is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(offset));
        if (onlyUnassigned && !string.IsNullOrWhiteSpace(workspaceId))
            throw new ArgumentException("workspaceId and onlyUnassigned cannot be combined.");
        return api.PostAsync<GetSessionsRq, GetAgentCapacityRs>($"{Agents}/capacity", new GetSessionsRq
        {
            MachineId = string.IsNullOrWhiteSpace(machineId) ? null : machineId.Trim(),
            IncludeCompleted = includeCompleted, Limit = limit, Offset = offset,
            WorkspaceId = string.IsNullOrWhiteSpace(workspaceId) ? null : workspaceId.Trim(),
            OnlyUnassigned = onlyUnassigned, IncludeContent = false
        }, cancellationToken);
    }
}
