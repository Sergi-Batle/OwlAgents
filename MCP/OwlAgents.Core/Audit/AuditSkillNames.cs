namespace OwlAgents.Core.Audit;

internal static class AuditSkillNames
{
    public static string Canonical(string name)
    {
        var value = name.Trim();
        while (true)
        {
            if (value.StartsWith("skill:", StringComparison.OrdinalIgnoreCase)) value = value[6..];
            else if (value.StartsWith('/') || value.StartsWith('$')) value = value[1..];
            else break;
        }
        return value.Split('/', '\\').Last().ToLowerInvariant();
    }
}
