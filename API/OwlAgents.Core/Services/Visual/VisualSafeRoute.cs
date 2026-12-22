namespace OwlAgents.Core.Services.Visual;

/// <summary>
/// Accepts ONLY producer-supplied route labels, never URLs or paths. Exact ordinal vocabulary;
/// no URI normalization, decoding, query stripping or implicit trust in an origin/default port.
/// </summary>
public static class VisualSafeRoute
{
    public static string? Classify(string? label) => label switch
    {
        "public_root" or "login" or "dashboard" or "properties" or "bookings" or "tasklist" or "userlist" => label,
        _ => null
    };
}
