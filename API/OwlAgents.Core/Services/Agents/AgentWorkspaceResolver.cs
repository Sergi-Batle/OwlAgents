namespace OwlAgents.Core.Services.Agents;

// Resuelve la ruta de trabajo de una sesion dentro del RootPath de un workspace. Mismo patron
// anti-traversal que AgentsPlansBusiness.ResolveInsideRoot / EvidenceBusiness.OpenFileAsync: la ruta
// resuelta debe quedar DENTRO del root, si no se rechaza.
public static class AgentWorkspaceResolver
{
    // null = la subruta se sale del workspace (traversal, ruta absoluta u otra unidad). Sin subruta
    // devuelve el propio root. No comprueba existencia en disco: eso lo decide el manager al lanzar.
    public static string? Resolve(string rootPath, string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Path.IsPathFullyQualified(rootPath)) return null;

        var root = Path.GetFullPath(rootPath.Trim());
        if (string.IsNullOrWhiteSpace(relativePath)) return root;

        var relative = relativePath.Trim();
        // Una ruta absoluta enviada como "subruta" no es un error de calculo: es un intento de salirse.
        if (Path.IsPathRooted(relative) || relative.StartsWith('\\') ||
            (relative.Length > 1 && char.IsAsciiLetter(relative[0]) && relative[1] == ':')) return null;

        var candidate = Path.GetFullPath(Path.Combine(root, relative));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!candidate.Equals(root, comparison) && !candidate.StartsWith(prefix, comparison)) return null;
        // Una subcarpeta enlazada no puede usarse para escapar del workspace autorizado.
        for (var part = new DirectoryInfo(candidate); part is not null && !part.FullName.Equals(root, comparison); part = part.Parent)
            if (part.Exists && part.LinkTarget is not null) return null;
        return candidate;
    }
}
