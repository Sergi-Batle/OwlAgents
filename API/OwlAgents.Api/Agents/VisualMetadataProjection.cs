using System.Security.Cryptography;
using System.Text;
using OwlAgents.Core.Services.Visual;

namespace OwlAgents.Api.Agents;

// Read-only contract guard, not a capture/runtime authority. Reject the whole malformed or
// mixed/global inventory rather than filtering it into an apparently valid owner view.
internal static class VisualMetadataProjection
{
    internal static bool Accepts(VisualScopedSessionsSnapshot s, string owner, string workspace)
    {
        if (s.Schema != VisualContract.Schema || s.OwnerUserId != owner || s.WorkspaceId != workspace ||
            s.ServerGeneration == Guid.Empty || s.Version < 0 || s.Workers is null || s.Runs is null || s.Windows is null || s.Tabs is null ||
            new[] { s.Workers.Count, s.Runs.Count, s.Windows.Count, s.Tabs.Count }.Any(n => n > 4096) ||
            !s.Enabled && (s.Workers.Count != 0 || s.Runs.Count != 0 || s.Windows.Count != 0 || s.Tabs.Count != 0)) return false;
        var workers = new Dictionary<Guid, VisualWorkerDto>();
        foreach (var worker in s.Workers)
            if (worker is null || worker.WorkerId == Guid.Empty || !Version(worker.Version, s.Version) ||
                !Opaque(worker.BrowserEpoch) || !workers.TryAdd(worker.WorkerId, worker)) return false;
        var runs = new Dictionary<Guid, VisualScopedRunDto>();
        var usedWorkers = new HashSet<Guid>();
        foreach (var run in s.Runs)
        {
            if (run is null || run.RunId == Guid.Empty || run.OwnerUserId != owner || run.WorkspaceId != workspace ||
                !Version(run.Version, s.Version) || !workers.TryGetValue(run.WorkerId, out var worker) ||
                run.BrowserEpoch != worker.BrowserEpoch || !runs.TryAdd(run.RunId, run)) return false;
            usedWorkers.Add(run.WorkerId);
        }
        if (usedWorkers.Count != workers.Count) return false;
        var windows = new Dictionary<Guid, VisualWindowDto>();
        foreach (var window in s.Windows)
            if (window is null || window.WindowId == Guid.Empty || !usedWorkers.Contains(window.WorkerId) ||
                !Version(window.Version, s.Version) || !windows.TryAdd(window.WindowId, window)) return false;
        var tabs = new Dictionary<string, VisualTabDto>(StringComparer.Ordinal);
        foreach (var tab in s.Tabs)
        {
            if (tab is null || !runs.TryGetValue(tab.RunId, out var run) || !windows.TryGetValue(tab.WindowId, out var window) ||
                run.WorkerId != window.WorkerId || run.BrowserEpoch != tab.BrowserEpoch || !Version(tab.Version, s.Version) ||
                !Opaque(tab.TargetId) || !Opaque(tab.BrowserContextId) || tab.TabId is null || !tabs.TryAdd(tab.TabId, tab) ||
                tab.TabId != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tab.BrowserEpoch + ":" + tab.TargetId)))[..24]) return false;
        }
        foreach (var window in windows.Values)
            if (window.ActiveTabId is { } active && (!tabs.TryGetValue(active, out var tab) || tab.WindowId != window.WindowId)) return false;
        return true;
    }
    private static bool Version(long value, long inventory) => value >= 0 && value <= inventory;
    private static bool Opaque(string? value) => value is { Length: >= 1 and <= 96 } && value.All(c =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');
}
