namespace OwlAgents.BaseTypes.Options;

// Use an application-specific directory outside the checkout.
public static class AgentRuntimePaths
{
    public static string DataDirectory(string? configured = null)
    {
        if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OwlAgents");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (OperatingSystem.IsMacOS())
            return Path.Combine(home, "Library", "Application Support", "OwlAgents");
        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        return Path.Combine(!string.IsNullOrWhiteSpace(xdg) && Path.IsPathFullyQualified(xdg)
            ? xdg : Path.Combine(home, ".local", "share"), "OwlAgents");
    }

    public static string PiSessionRoot(string? configured = null, string? dataDirectory = null)
        => string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(DataDirectory(dataDirectory), "pi-sessions")
            : Path.GetFullPath(configured);
}
