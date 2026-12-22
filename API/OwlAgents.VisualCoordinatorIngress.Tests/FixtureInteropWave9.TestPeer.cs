using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OwlAgents.VisualEndToEnd.Tests;

namespace OwlAgents.VisualCoordinatorIngress.Tests.InteropWave9;

internal sealed class FixtureInteropWave9Child : IAsyncDisposable
{
    private readonly Process _process;
    private readonly Task _pump;
    private readonly Task<string> _stderr;
    private readonly Channel<JsonElement> _messages = Channel.CreateUnbounded<JsonElement>();
    private readonly SemaphoreSlim _rpc = new(1, 1);
    private readonly List<string> _secrets = [];
    private readonly List<string> _eventNames = [];
    private int _id;
    private long _sequence;
    private string? _session;
    private Uri? _boundAddress;
    private bool? _portClosedAfterExit;
    internal bool SecretLeak;
    internal readonly DateTime CreationUtc;
    internal int ProcessId => _process.Id;
    internal int? ExitCode => _process.HasExited ? _process.ExitCode : null;
    internal JsonElement Stopped;
    internal static readonly List<object> Cleanups = [];
    internal static readonly List<string> BoundAddresses = [];

    private FixtureInteropWave9Child(Process process)
    {
        _process = process; CreationUtc = process.StartTime.ToUniversalTime();
        _stderr = process.StandardError.ReadToEndAsync();
        _pump = Pump();
    }
    internal static async Task<FixtureInteropWave9Child> Start(string[]? args = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = new UTF8Encoding(false), StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetTempPath() };
        if (string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
        foreach (var arg in args ?? ["--host", "--fixture-only", "--private-stdio"]) start.ArgumentList.Add(arg);
        var process = Process.Start(start) ?? throw new InvalidOperationException("child start failed");
        var child = new FixtureInteropWave9Child(process);
        if (args is not null) return child;
        try
        {
            var boot = await child.Next(); Check.Equal("ready", Event(boot), "ready event");
            Check.Equal(process.Id, boot.GetProperty("processId").GetInt32(), "original child PID");
            Check.Equal(child.CreationUtc.Ticks, boot.GetProperty("processCreatedUtc").GetDateTime().ToUniversalTime().Ticks, "original child creation time");
            return child;
        }
        catch { await child.DisposeAsync(); throw; }
    }
    internal async Task<JsonElement> Command(string op, object? extra = null)
    {
        await _rpc.WaitAsync();
        try
        {
            var id = "r" + ++_id;
            var map = new Dictionary<string, object?> { ["schema"] = Protocol.Schema, ["op"] = op, ["id"] = id };
            if (extra is not null) foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) map.Add(p.Name, p.Value.Clone());
            await Raw(JsonSerializer.Serialize(map));
            var response = await Next();
            Check.Equal(id, response.GetProperty("id").GetString()!, "response correlates request");
            return response;
        }
        finally { _rpc.Release(); }
    }
    internal Task Raw(string value) => _process.StandardInput.WriteLineAsync(value);
    internal async Task<JsonElement> Next()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        return await _messages.Reader.ReadAsync(timeout.Token);
    }
    internal async Task<JsonElement> Provision(object[] runs, int ttl = 30000, int heartbeat = 5000)
    {
        var response = await Command("start", new { leaseTtlMs = ttl, heartbeatTimeoutMs = heartbeat, runs });
        Check.Equal("provisioned", Event(response), "private provisioned response");
        BoundAddresses.Add(response.GetProperty("loopbackBaseUrl").GetString()!);
        return response;
    }
    internal async Task<JsonElement> Inspect() => await Command("inspect");
    internal static string Event(JsonElement message) => message.GetProperty("event").GetString()!;
    private async Task Pump()
    {
        Exception? error = null;
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                Check.That(line.Length <= 65536, "bounded host output");
                using var doc = Protocol.Parse(line); var value = doc.RootElement.Clone();
                Check.Equal(Protocol.Schema, value.GetProperty("schema").GetString()!, "host schema");
                Check.Equal(++_sequence, value.GetProperty("sequence").GetInt64(), "ordered host stdout");
                var session = value.GetProperty("sessionId").GetString()!;
                _session ??= session; Check.Equal(_session, session, "single host session");
                var name = Event(value); _eventNames.Add(name);
                string[] payloadKeys = name switch {
                    "ready" => ["processId", "processCreatedUtc"],
                    "provisioned" => ["sensitive", "loopbackBaseUrl", "controlTimeoutMs", "heartbeatTimeoutMs", "leases"],
                    "pong" => ["remainingMs"], "status" => ["runs"],
                    "revoked" => ["slot", "terminal", "alreadyTerminal", "run"],
                    "error" => ["code", "terminal"], "stopped" => ["reason", "listenerClosed", "runs"],
                    _ => throw new InvalidDataException("unknown output event") };
                Check.That(Protocol.Shape(value, ["schema", "event", "sequence", "id", "sessionId", .. payloadKeys]), "exact output envelope, no log/echo fields");
                if (name == "provisioned")
                {
                    Check.That(_secrets.Count == 0 && value.GetProperty("sensitive").GetBoolean(), "only one sensitive response");
                    _boundAddress = new(value.GetProperty("loopbackBaseUrl").GetString()!);
                    Check.That(_boundAddress.Scheme == "http" && _boundAddress.Host == "127.0.0.1" && _boundAddress.Port > 0, "only newly issued loopback listener");
                    foreach (var lease in value.GetProperty("leases").EnumerateArray())
                    {
                        _secrets.Add(lease.GetProperty("producer").GetProperty("authorization").GetString()![7..]);
                        _secrets.Add(lease.GetProperty("viewer").GetProperty("authorization").GetString()![7..]);
                        _secrets.Add(lease.GetProperty("producer").GetProperty("hello").GetProperty("token").GetString()!);
                    }
                }
                else if (_secrets.Any(line.Contains)) SecretLeak = true;
                if (name == "stopped") Stopped = value;
                await _messages.Writer.WriteAsync(value);
            }
        }
        catch (Exception ex) { error = ex; }
        finally { _messages.Writer.TryComplete(error); }
    }
    internal async Task WaitExit(int expected)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await _process.WaitForExitAsync(timeout.Token); await _pump;
        Check.Equal(expected, _process.ExitCode, "host exit");
        var stderr = await _stderr;
        Check.Equal(0, stderr.Length, "no host stderr/log output");
        Check.That(!SecretLeak, "secret only in private provisioned message");
        await VerifyPortClosed();
    }
    private async Task VerifyPortClosed()
    {
        if (_boundAddress is null || _portClosedAfterExit == true) return;
        using var tcp = new System.Net.Sockets.TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await tcp.ConnectAsync(System.Net.IPAddress.Loopback, _boundAddress.Port, timeout.Token); _portClosedAfterExit = false; }
        catch (System.Net.Sockets.SocketException ex) when (ex.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused) { _portClosedAfterExit = true; }
        Check.That(_portClosedAfterExit == true, "parent independently verifies owned listener closed after original child exit");
    }
    internal void Eof() => _process.StandardInput.Close();
    public async ValueTask DisposeAsync()
    {
        var stderrBytes = -1;
        try
        {
            if (!_process.HasExited) Eof();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _process.WaitForExitAsync(timeout.Token); await _pump;
            var stderr = await _stderr; stderrBytes = Encoding.UTF8.GetByteCount(stderr);
            Check.That(stderr.Length == 0 && !SecretLeak, "private child output remains sanitized");
            await VerifyPortClosed();
        }
        finally
        {
            var exited = _process.HasExited;
            Cleanups.Add(new { processId = _process.Id, creationDateUtc = CreationUtc, exited, exitCode = exited ? (int?)_process.ExitCode : null,
                bootstrapped = _eventNames.Contains("provisioned"),
                listenerClosed = Stopped.ValueKind == JsonValueKind.Object && Stopped.TryGetProperty("listenerClosed", out var closed) ? (bool?)closed.GetBoolean() : null,
                ownedPort = _boundAddress?.Port, portClosedAfterExit = _portClosedAfterExit,
                protocolEvents = _eventNames.ToArray(), secretLeak = SecretLeak, stderrBytes });
            if (exited) _process.Dispose();
            _rpc.Dispose();
        }
    }
}
