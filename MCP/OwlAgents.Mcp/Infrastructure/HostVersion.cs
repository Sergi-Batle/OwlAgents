using System.Reflection;
using System.Diagnostics;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>Build identity captured in the binary, never queried from a live worktree.</summary>
internal static class HostVersion
{
    private static readonly Assembly Assembly = typeof(HostVersion).Assembly;
    internal static string Version { get; } = Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetName().Version?.ToString() ?? "unknown";
    internal static string Commit { get; } = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "Commit")?.Value ?? "unknown";
    internal static DateTimeOffset StartedAt { get; } = ProcessStartedAt();

    private static DateTimeOffset ProcessStartedAt()
    {
        using var process = Process.GetCurrentProcess();
        return new DateTimeOffset(process.StartTime.ToUniversalTime());
    }
}
