using System.Diagnostics;
using OwlAgents.Core.Services.Codex;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class CodexProcessHealthTests
{
    [Fact]
    public void DescendantCountIncludesGrandchildrenAndExcludesOtherApplications()
    {
        var parents = new Dictionary<int, int>
        {
            [10] = 1, [11] = 10, [12] = 11, [13] = 10,
            [20] = 1, [21] = 20, [22] = 21
        };
        Assert.Equal(3, CodexProcessHealth.CountDescendants(10, parents));
        Assert.Equal(2, CodexProcessHealth.CountDescendants(20, parents));
        Assert.Equal(0, CodexProcessHealth.CountDescendants(99, parents));
    }

    [Fact]
    public void ProcessSnapshotReportsRealHandlesAndMemoryWithoutLaunchingAnAgent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var process = Process.GetCurrentProcess();
        var health = CodexProcessHealth.Capture(process);
        Assert.NotNull(health);
        Assert.Equal(Environment.ProcessId, health.ProcessId);
        Assert.True(health.Handles > 0);
        Assert.True(health.WorkingSet > 0);
        Assert.True(health.Descendants >= health.DirectChildren);
    }
}
