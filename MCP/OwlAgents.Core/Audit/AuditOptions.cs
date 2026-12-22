namespace OwlAgents.Core.Audit;

public sealed record AuditSource(string Provider, string Root, bool Archived = false, bool OwlManaged = false)
{
    public string? InternalSessionId(string file)
    {
        if (!OwlManaged) return null;
        var relative = Path.GetRelativePath(Root, file);
        var directory = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        return Guid.TryParse(directory, out var id) ? id.ToString("N") : null;
    }
}

public sealed class AuditOptions
{
    public const int MinimumResponseBytes = 4096;
    public const int MaximumResponseBytes = 2000000;
    public const int DefaultResponseBytes = 200000;
    public IReadOnlyList<AuditSource> Sources { get; }
    public int MaxResponseBytes { get; }
    public long MaxCacheBytes { get; init; } = 16 * 1024 * 1024;

    public AuditOptions(string home, string? owlPiRoot = null, int maxResponseBytes = DefaultResponseBytes)
    {
        if (maxResponseBytes is < MinimumResponseBytes or > MaximumResponseBytes)
            throw new ArgumentException($"maxResponseBytes must be from {MinimumResponseBytes} to {MaximumResponseBytes}.");
        MaxResponseBytes = maxResponseBytes;
        home = Path.GetFullPath(home);
        List<AuditSource> sources =
        [
            new("claude", Path.Combine(home, ".claude", "projects")),
            new("codex", Path.Combine(home, ".codex", "sessions")),
            new("codex", Path.Combine(home, ".codex", "archived_sessions"), true),
            new("pi", Path.Combine(home, ".pi", "agent", "sessions"))
        ];
        if (!string.IsNullOrWhiteSpace(owlPiRoot))
            sources.Add(new("pi", Path.GetFullPath(owlPiRoot), OwlManaged: true));
        Sources = sources;
    }

    public static AuditOptions FromEnvironment(int defaultResponseBytes = DefaultResponseBytes) => new(
        Environment.GetEnvironmentVariable("OWLAGENTS_AUDIT_HOME") is { Length: > 0 } home
            ? home : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        Environment.GetEnvironmentVariable("OWLAGENTS_AUDIT_PI_ROOT") is { Length: > 0 } root
            ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "OwlCore", "pi-sessions"),
        Environment.GetEnvironmentVariable("OWLAGENTS_AUDIT_MAX_RESPONSE_BYTES") is { Length: > 0 } raw
            ? int.TryParse(raw, out var bytes) ? bytes : throw new ArgumentException("OWLAGENTS_AUDIT_MAX_RESPONSE_BYTES must be an integer.")
            : defaultResponseBytes)
        { MaxCacheBytes = ReadCacheBytes() };

    private static long ReadCacheBytes()
    {
        var raw = Environment.GetEnvironmentVariable("OWLAGENTS_AUDIT_CACHE_BYTES");
        if (string.IsNullOrWhiteSpace(raw)) return 16 * 1024 * 1024;
        return long.TryParse(raw, out var value) && value is >= 0 and <= 1024L * 1024 * 1024
            ? value : throw new ArgumentException("OWLAGENTS_AUDIT_CACHE_BYTES must be from 0 to 1073741824.");
    }
}
