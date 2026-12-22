using System.Diagnostics;
using System.Net.Sockets;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

/// <summary>
/// Las instantaneas de herramientas solo leen ficheros regulares y nunca bloquean el bucle de
/// lectura del CLI (regresion: <c>stat /dev/console</c> colgaba sesiones pi en Running).
/// </summary>
public sealed class FileSnapshotReaderTests : IDisposable
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "owl-snap-" + Guid.NewGuid().ToString("N")[..12]);

    public FileSnapshotReaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temporal */ }
    }

    [Fact]
    public void Probe_AcceptsOnlyRegularFiles()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = WriteFile("a.cs", "class A {}");
        var fifo = MakeFifo("pipe.cs");
        var socketPath = Path.Combine(_dir, "s.sock");
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        socket.Bind(new UnixDomainSocketEndPoint(socketPath));
        var toFile = Path.Combine(_dir, "to-file.cs");
        File.CreateSymbolicLink(toFile, file);
        var toConsole = Path.Combine(_dir, "to-console.cs");
        File.CreateSymbolicLink(toConsole, "/dev/console");

        Assert.Equal(SnapshotFileKind.Regular, FileSnapshotReader.Probe(file));
        Assert.Equal(SnapshotFileKind.Regular, FileSnapshotReader.Probe(toFile));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe("/dev/console"));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe("/dev/null"));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe(fifo));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe(socketPath));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe(toConsole));
        Assert.Equal(SnapshotFileKind.Other, FileSnapshotReader.Probe(_dir));
        Assert.Equal(SnapshotFileKind.Missing, FileSnapshotReader.Probe(Path.Combine(_dir, "missing.cs")));
    }

    [Fact]
    public async Task Read_ReturnsTextOnlyForRegularFilesAndNeverBlocks()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = WriteFile("a.cs", "class A {}\n");
        var fifo = MakeFifo("pipe.cs");

        Assert.Equal(FileSnapshot.FromText("class A {}\n"), await ReadGuarded(file));
        Assert.Equal(FileSnapshot.FromText("class A {}\n"), await ReadGuarded("a.cs", _dir));
        Assert.Equal(FileSnapshot.Missing, await ReadGuarded(Path.Combine(_dir, "missing.cs")));
        Assert.Equal(FileSnapshot.Unavailable, await ReadGuarded("/dev/console"));
        Assert.Equal(FileSnapshot.Unavailable, await ReadGuarded("/dev/null"));
        Assert.Equal(FileSnapshot.Unavailable, await ReadGuarded(fifo));
    }

    [Fact]
    public async Task Read_SkipsFilesOverTheSizeCap()
    {
        var path = Path.Combine(_dir, "big.txt");
        await using (var stream = File.Create(path)) stream.SetLength(FileSnapshotReader.MaxBytes + 1);
        var atCap = Path.Combine(_dir, "cap.txt");
        await using (var stream = File.Create(atCap)) stream.SetLength(FileSnapshotReader.MaxBytes);

        Assert.Equal(FileSnapshot.Unavailable, await ReadGuarded(path));
        Assert.Equal(FileSnapshotState.Text, (await ReadGuarded(atCap)).State);
    }

    [Fact]
    public async Task ReadManyAsync_GivesUpOnAHungReadWithoutRetryingIt()
    {
        var hung = Path.Combine(_dir, "hung.cs");
        var fine = Path.Combine(_dir, "fine.cs");
        using var release = new ManualResetEventSlim();
        var calls = 0;
        FileSnapshot Reader(string path)
        {
            Interlocked.Increment(ref calls);
            if (path == hung) release.Wait();
            return FileSnapshot.FromText(Path.GetFileName(path));
        }

        var watch = Stopwatch.StartNew();
        var first = await FileSnapshotReader.ReadManyAsync(null, [hung], TimeSpan.FromMilliseconds(200), Reader)
            .WaitAsync(Guard);
        Assert.Equal(FileSnapshot.Unavailable, Assert.Single(first));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.True(FileSnapshotReader.IsStalled(hung));

        // Mientras siga colgada no se lanza otra lectura de esa ruta; las demas se leen en orden.
        var second = await FileSnapshotReader.ReadManyAsync(null, [hung, fine], TimeSpan.FromSeconds(5), Reader)
            .WaitAsync(Guard);
        Assert.Equal(new[] { FileSnapshot.Unavailable, FileSnapshot.FromText("fine.cs") }, second);
        Assert.Equal(2, Volatile.Read(ref calls));

        release.Set();
        var deadline = DateTime.UtcNow + Guard;
        while (FileSnapshotReader.IsStalled(hung) && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.False(FileSnapshotReader.IsStalled(hung));
    }

    [Fact]
    public void Extract_KeepsRegularFilesAndDropsDevicesAndFifos()
    {
        if (OperatingSystem.IsWindows()) return;
        var file = WriteFile("a.cs", "class A {}");
        MakeFifo("pipe.cs");

        var paths = PiCommandFilePaths.Extract(
            """{"command":"stat -f '%Sp %N' /dev/console; ls -ld /dev/console /dev/null 'pipe.cs' 'a.cs'"}""", _dir);

        Assert.Equal(new[] { file }, paths);
    }

    private static Task<FileSnapshot> ReadGuarded(string path, string? cwd = null)
        => Task.Run(() => FileSnapshotReader.Read(cwd, path)).WaitAsync(Guard);

    private string WriteFile(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private string MakeFifo(string name)
    {
        var path = Path.Combine(_dir, name);
        using var mkfifo = Process.Start(new ProcessStartInfo("mkfifo", [path]) { UseShellExecute = false })!;
        mkfifo.WaitForExit();
        Assert.Equal(0, mkfifo.ExitCode);
        return path;
    }
}
