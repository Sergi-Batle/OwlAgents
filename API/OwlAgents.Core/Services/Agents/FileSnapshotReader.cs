using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace OwlAgents.Core.Services.Agents;

/// <summary>
/// Lee las instantaneas (antes y despues) de los ficheros que toca una herramienta de agente sin
/// poder colgar el bucle que lee el stdout del CLI. Solo lee ficheros regulares y acotados: un
/// <c>File.ReadAllText</c> sobre <c>/dev/console</c> (que <c>File.Exists</c> acepta) se bloqueaba
/// para siempre, el bucle dejaba de leer, la tuberia de pi se llenaba y la sesion quedaba
/// <c>Running</c> sin avanzar ni registrar errores.
/// </summary>
internal static class FileSnapshotReader
{
    /// <summary>Tope de una instantanea; un fichero mayor no se contrasta.</summary>
    public const long MaxBytes = 4 * 1024 * 1024;

    /// <summary>Tiempo maximo que un evento del bucle de lectura espera a sus instantaneas.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromSeconds(2);

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // Pseudo-sistemas de ficheros: nunca son codigo del worktree, sus nodos pueden bloquear y
    // /dev/fd/N reabre (comparte offset con) un descriptor del propio servidor.
    private static readonly string[] UnixSpecialRoots = ["/dev", "/proc", "/sys"];

    // Rutas cuya lectura agoto el tiempo y sigue en curso: no se lanza otra hasta que termine,
    // asi un fichero colgado retiene como mucho un hilo.
    private static readonly ConcurrentDictionary<string, byte> Stalled = new(PathComparer);

    public static string? ResolveFullPath(string? cwd, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try { return Path.GetFullPath(Path.IsPathFullyQualified(path) ? path : Path.Combine(cwd ?? "", path)); }
        catch { return null; }
    }

    public static bool IsSpecialPath(string fullPath)
    {
        if (OperatingSystem.IsWindows())
            return fullPath.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                fullPath.StartsWith("//./", StringComparison.Ordinal);
        foreach (var root in UnixSpecialRoots)
            if (fullPath.Equals(root, StringComparison.Ordinal) ||
                fullPath.StartsWith(root + "/", StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// Tipo real de la ruta, siguiendo enlaces: <see cref="SnapshotFileKind.Regular"/> solo para
    /// ficheros regulares fuera de /dev, /proc y /sys; dispositivos, FIFOs, sockets y directorios
    /// son <see cref="SnapshotFileKind.Other"/>. No abre el fichero.
    /// </summary>
    public static SnapshotFileKind Probe(string fullPath)
    {
        if (IsSpecialPath(fullPath)) return SnapshotFileKind.Other;
        try
        {
            SnapshotFileKind kind;
            if (OperatingSystem.IsWindows())
                kind = File.Exists(fullPath)
                    ? (File.GetAttributes(fullPath) & FileAttributes.Device) == 0 ? SnapshotFileKind.Regular : SnapshotFileKind.Other
                    : Directory.Exists(fullPath) ? SnapshotFileKind.Other : SnapshotFileKind.Missing;
            else if (UnixFileType.TryGet(fullPath, out var type))
                kind = type switch
                {
                    null => SnapshotFileKind.Missing,
                    UnixFileType.Regular => SnapshotFileKind.Regular,
                    _ => SnapshotFileKind.Other
                };
            else
                // Sin sonda de tipo fiable: la exclusion de /dev y el tiempo limite de ReadManyAsync
                // siguen impidiendo que una FIFO cuelgue el bucle.
                kind = File.Exists(fullPath) ? SnapshotFileKind.Regular
                    : Directory.Exists(fullPath) ? SnapshotFileKind.Other : SnapshotFileKind.Missing;

            // Un enlace (p. ej. a.txt -> /dev/fd/3) cuyo destino final es un pseudo-fichero.
            if (kind == SnapshotFileKind.Regular &&
                File.ResolveLinkTarget(fullPath, returnFinalTarget: true) is { } target &&
                IsSpecialPath(target.FullName))
                return SnapshotFileKind.Other;
            return kind;
        }
        catch { return SnapshotFileKind.Other; }
    }

    /// <summary>
    /// Lectura sincrona. Solo puede bloquear ante un sistema de ficheros colgado o una carrera que
    /// cambie el fichero por una FIFO; desde un bucle de lectura usar <see cref="ReadManyAsync(string?, IReadOnlyList{string}, TimeSpan?)"/>.
    /// </summary>
    public static FileSnapshot Read(string? cwd, string path)
        => ResolveFullPath(cwd, path) is { } full ? ReadFull(full) : FileSnapshot.Unavailable;

    public static async Task<FileSnapshot> ReadAsync(string? cwd, string path, TimeSpan? budget = null)
        => (await ReadManyAsync(cwd, [path], budget).ConfigureAwait(false))[0];

    /// <summary>
    /// Lee las rutas en orden fuera del hilo del llamante con un presupuesto comun. Lo que no
    /// llega a tiempo, o no es un fichero regular acotado, vuelve como <see cref="FileSnapshot.Unavailable"/>
    /// y el llamante no debe contrastarlo; el evento sigue procesandose en su orden.
    /// </summary>
    public static Task<IReadOnlyList<FileSnapshot>> ReadManyAsync(string? cwd, IReadOnlyList<string> paths,
        TimeSpan? budget = null)
        => ReadManyAsync(cwd, paths, budget ?? DefaultBudget, ReadFull);

    internal static async Task<IReadOnlyList<FileSnapshot>> ReadManyAsync(string? cwd, IReadOnlyList<string> paths,
        TimeSpan budget, Func<string, FileSnapshot> reader)
    {
        var results = new FileSnapshot[paths.Count];
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < paths.Count; i++)
        {
            results[i] = FileSnapshot.Unavailable;
            var remaining = budget - clock.Elapsed;
            if (remaining <= TimeSpan.Zero) continue;
            if (ResolveFullPath(cwd, paths[i]) is not { } full || Stalled.ContainsKey(full)) continue;

            // Hilo propio y no del pool: una lectura colgada no debe restar hilos al resto de la API.
            var read = Task.Factory.StartNew(() => reader(full), CancellationToken.None,
                TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach, TaskScheduler.Default);
            try { results[i] = await read.WaitAsync(remaining).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                if (Stalled.TryAdd(full, 0))
                    _ = read.ContinueWith(done =>
                    {
                        _ = done.Exception;
                        Stalled.TryRemove(full, out _);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (Exception) { /* lector fallido: la ruta queda sin instantanea */ }
        }
        return results;
    }

    internal static bool IsStalled(string fullPath) => Stalled.ContainsKey(fullPath);

    private static FileSnapshot ReadFull(string fullPath)
    {
        switch (Probe(fullPath))
        {
            case SnapshotFileKind.Missing: return FileSnapshot.Missing;
            case SnapshotFileKind.Other: return FileSnapshot.Unavailable;
        }
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            var length = stream.Length;
            if (length > MaxBytes) return FileSnapshot.Unavailable;
            // Solo los bytes que tenia al abrirlo: un fichero que crece no alarga la lectura.
            var buffer = new byte[length];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            // Misma decodificacion que File.ReadAllText: UTF-8 con deteccion de BOM.
            using var text = new StreamReader(new MemoryStream(buffer, 0, count), Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            return FileSnapshot.FromText(text.ReadToEnd());
        }
        catch (FileNotFoundException) { return FileSnapshot.Missing; }
        catch (DirectoryNotFoundException) { return FileSnapshot.Missing; }
        catch { return FileSnapshot.Unavailable; }
    }

    /// <summary>
    /// Tipo de fichero Unix (S_IFMT) via <c>SystemNative_Stat</c>, la misma llamada que usa el
    /// runtime de .NET: su <c>FileStatus</c> empieza por <c>Flags</c> y <c>Mode</c> (int32) en todas
    /// las plataformas Unix, a diferencia del <c>struct stat</c> de libc. Se valida contra "/" y el
    /// ejecutable del proceso antes de fiarse de ella.
    /// </summary>
    private static class UnixFileType
    {
        public const int Regular = 0x8000;
        private const int DirectoryType = 0x4000, TypeMask = 0xF000;
        private const int ModeOffset = 4, StatusBufferSize = 512;
        private static readonly Lazy<bool> Usable = new(SelfCheck);

        [DllImport("libSystem.Native", EntryPoint = "SystemNative_Stat")]
        private static extern int Stat([MarshalAs(UnmanagedType.LPUTF8Str)] string path, [Out] byte[] output);

        /// <returns>false si la sonda no esta disponible; si lo esta, type es null cuando la ruta no existe o no se puede consultar.</returns>
        public static bool TryGet(string path, out int? type)
        {
            type = null;
            if (!Usable.Value) return false;
            type = Raw(path);
            return true;
        }

        private static int? Raw(string path)
        {
            var status = new byte[StatusBufferSize];
            if (Stat(path, status) != 0) return null;
            return MemoryMarshal.Read<int>(status.AsSpan(ModeOffset)) & TypeMask;
        }

        private static bool SelfCheck()
        {
            try
            {
                var regular = Environment.ProcessPath;
                if (string.IsNullOrEmpty(regular)) regular = typeof(object).Assembly.Location;
                return !string.IsNullOrEmpty(regular) && Raw("/") == DirectoryType && Raw(regular) == Regular;
            }
            catch { return false; }
        }
    }
}

internal enum SnapshotFileKind { Missing, Regular, Other }

internal enum FileSnapshotState { Missing, Text, Unavailable }

/// <summary>Contenido de un fichero en un instante: texto, inexistente o no contrastable.</summary>
internal readonly record struct FileSnapshot(FileSnapshotState State, string? Text)
{
    public static FileSnapshot Missing => new(FileSnapshotState.Missing, null);
    public static FileSnapshot Unavailable => new(FileSnapshotState.Unavailable, null);
    public static FileSnapshot FromText(string text) => new(FileSnapshotState.Text, text);
    public bool IsAvailable => State != FileSnapshotState.Unavailable;
}
