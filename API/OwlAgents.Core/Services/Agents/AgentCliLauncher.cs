using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace OwlAgents.Core.Services.Agents;

// Helpers compartidos por los managers directos (claude/pi) para localizar y lanzar CLIs de agente.
// Los shims .cmd/.bat (npm/pnpm/nvm) no son ejecutables directos con salida redirigida: se envuelven
// en `cmd.exe /c` (mismo patron verificado con las CLI de agentes).
public static class AgentCliLauncher
{
    // Busca el ejecutable: ruta de config (si existe el archivo), PATH probando exeNames en orden, y
    // por ultimo rutas conocidas de instalacion. null si no aparece.
    public static string? ResolveExe(string? configPath, IReadOnlyList<string> exeNames,
        IReadOnlyList<string> knownPaths)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            var configured = Path.GetFullPath(configPath);
            return File.Exists(configured) ? configured : null;
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator,
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            foreach (var name in exeNames)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }

        var candidates = knownPaths.AsEnumerable();
        if (!OperatingSystem.IsWindows())
            candidates = candidates.Concat(UnixSearchDirectories(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                .SelectMany(directory => exeNames.Select(name => Path.Combine(directory, name))));
        return candidates.FirstOrDefault(File.Exists);
    }

    // launchd no carga .zshrc: tanto la resolucion del CLI como sus hijos (p.ej. env node)
    // necesitan las rutas de Homebrew Apple Silicon/Intel y de las instalaciones por usuario.
    internal static IReadOnlyList<string> UnixSearchDirectories(string home) =>
    [
        Path.Combine(home, ".local", "bin"),
        Path.Combine(home, ".npm-global", "bin"),
        Path.Combine(home, ".local", "share", "pnpm"),
        Path.Combine(home, ".volta", "bin"),
        Path.Combine(home, ".bun", "bin"),
        "/opt/homebrew/bin", "/opt/homebrew/opt/node@24/bin", "/opt/homebrew/opt/node@22/bin",
        "/usr/local/bin", "/usr/local/opt/node@24/bin", "/usr/local/opt/node@22/bin", "/usr/bin", "/bin"
    ];

    internal static IReadOnlyList<string> MacCodexPaths(string applicationsDirectory) =>
    [
        Path.Combine(applicationsDirectory, "ChatGPT.app", "Contents", "Resources", "codex-cli",
            "CodexCLI.app", "Contents", "MacOS", "codex"),
        Path.Combine(applicationsDirectory, "Codex.app", "Contents", "Resources", "codex")
    ];

    // La ruta cacheada vale mientras el archivo exista: la app de escritorio de Codex borra sus
    // carpetas bin\<hash> al actualizarse y una ruta muerta tumbaba todos los arranques.
    public static string? ResolveCached(ref string? cache, Func<string?> resolve)
    {
        if (cache is { } cached && File.Exists(cached)) return cached;
        return cache = resolve();
    }

    // Arranca con la ruta cacheada. Si el ejecutable desaparece entre la comprobacion y el arranque,
    // invalida la cache y hace un unico reintento con la ruta vuelta a resolver.
    public static T StartResolved<T>(ref string? cache, Func<string?> resolve, Func<string, T> start,
        string notFoundMessage, Action<string, Win32Exception>? onRetry = null)
    {
        var exe = ResolveCached(ref cache, resolve) ?? throw new FileNotFoundException(notFoundMessage);
        try
        {
            return start(exe);
        }
        catch (Win32Exception ex) when (IsMissingExecutable(ex))
        {
            onRetry?.Invoke(exe, ex);
            cache = null;
            var retryExe = ResolveCached(ref cache, resolve) ?? throw new FileNotFoundException(notFoundMessage, exe, ex);
            return start(retryExe);
        }
    }

    // ERROR_FILE_NOT_FOUND (2) / ERROR_PATH_NOT_FOUND (3) de CreateProcess; ENOENT (2) fuera de Windows.
    public static bool IsMissingExecutable(Win32Exception ex) => ex.NativeErrorCode is 2 or 3;

    // ProcessStartInfo con stdio UTF-8 sin BOM redirigido; los .cmd/.bat van via `cmd.exe /c`.
    public static ProcessStartInfo CreatePsi(string exe, IReadOnlyList<string> args, string workingDirectory)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var psi = new ProcessStartInfo
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = utf8,
            StandardOutputEncoding = utf8,
            StandardErrorEncoding = utf8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory
        };

        if (OperatingSystem.IsWindows() && IsShim(exe))
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(exe);
        }
        else
        {
            psi.FileName = exe;
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        if (!OperatingSystem.IsWindows())
        {
            var directories = (psi.Environment["PATH"] ?? "").Split(Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries).Concat(
                new[] { Path.GetDirectoryName(Path.GetFullPath(exe))! }).Concat(
                UnixSearchDirectories(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
            psi.Environment["PATH"] = string.Join(Path.PathSeparator, directories.Distinct(StringComparer.Ordinal));
        }
        return psi;
    }

    public static bool IsShim(string exe)
        => exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
           exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
}
