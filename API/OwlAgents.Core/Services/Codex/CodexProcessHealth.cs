using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace OwlAgents.Core.Services.Codex;

internal static class CodexProcessHealth
{
    internal sealed record Snapshot(int ProcessId, int DirectChildren, int Descendants, int Handles, long WorkingSet);

    internal static Snapshot? Capture(Process process)
    {
        if (!OperatingSystem.IsWindows()) return CaptureUnix(process);
        using var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        var parents = new Dictionary<int, int>();
        if (Process32First(snapshot, ref entry))
            do { parents[(int)entry.ProcessId] = (int)entry.ParentProcessId; }
            while (Process32Next(snapshot, ref entry));
        else throw new Win32Exception(Marshal.GetLastWin32Error());
        process.Refresh();
        return new Snapshot(process.Id, parents.Count(pair => pair.Value == process.Id),
            CountDescendants(process.Id, parents), process.HandleCount, process.WorkingSet64);
    }

    private static Snapshot CaptureUnix(Process process)
    {
        // ps esta disponible en macOS y Linux. No se inspeccionan argumentos ni entornos,
        // que podrian contener secretos; solo PID y PPID de los procesos.
        using var ps = Process.Start(new ProcessStartInfo("/bin/ps")
        {
            ArgumentList = { "-A", "-o", "pid=,ppid=" },
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        }) ?? throw new InvalidOperationException("No se pudo consultar el arbol de procesos Codex.");
        var output = ps.StandardOutput.ReadToEndAsync();
        if (!ps.WaitForExit(2000))
        {
            ps.Kill(entireProcessTree: true);
            throw new TimeoutException("La consulta de procesos Codex ha excedido 2 segundos.");
        }
        if (ps.ExitCode != 0) throw new InvalidOperationException("ps no pudo consultar los procesos Codex.");
        var parents = ParseUnixParents(output.GetAwaiter().GetResult());
        process.Refresh();
        // Windows handles no tiene un equivalente portable; 0 significa no medido.
        return new Snapshot(process.Id, parents.Count(pair => pair.Value == process.Id),
            CountDescendants(process.Id, parents), 0, process.WorkingSet64);
    }

    internal static IReadOnlyDictionary<int, int> ParseUnixParents(string output)
    {
        var result = new Dictionary<int, int>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && int.TryParse(fields[0], out var pid) && int.TryParse(fields[1], out var ppid))
                result[pid] = ppid;
        }
        return result;
    }

    internal static int CountDescendants(int root, IReadOnlyDictionary<int, int> parents)
    {
        var found = new HashSet<int> { root };
        var queue = new Queue<int>();
        queue.Enqueue(root);
        while (queue.TryDequeue(out var parent))
            foreach (var pair in parents)
                if (pair.Value == parent && found.Add(pair.Key)) queue.Enqueue(pair.Key);
        return found.Count - 1;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public UIntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
}
