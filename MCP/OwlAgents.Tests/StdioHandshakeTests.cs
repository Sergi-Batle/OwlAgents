using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OwlAgents.Tests;

public sealed class StdioHandshakeTests
{
    private static string ServerDll => typeof(OwlAgents.Mcp.Program).Assembly.Location;

    [Fact(Timeout = 60_000)]
    public async Task InitializeInitializedAndToolsListKeepStdoutJsonOnly()
    {
        await using var server = StdioServer.Start();
        await server.SendAsync("initialize", 1, new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { roots = new { listChanged = true } },
            clientInfo = new { name = "handshake-test", version = "1" }
        });

        var initialize = await server.ReadLineAsync();
        AssertRpc(initialize, id: 1);
        Assert.Equal("2025-03-26", initialize.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.True(initialize.RootElement.GetRawText().Length < 4_096);

        await server.SendAsync("notifications/initialized", id: null, new { });
        await server.SendAsync("tools/list", 2, new { });
        var tools = await server.ReadLineAsync();
        AssertRpc(tools, id: 2);
        Assert.True(tools.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() > 10);

        Assert.All(server.StdoutLines, line =>
        {
            using var parsed = JsonDocument.Parse(line);
            Assert.Equal("2.0", parsed.RootElement.GetProperty("jsonrpc").GetString());
        });
    }

    [Fact(Timeout = 60_000)]
    public async Task BufferedToolsListDoesNotPrecedeInitialize()
    {
        await using var server = StdioServer.Start();
        await server.WaitForStderrAsync("Application started");
        await server.SendAsync("tools/list", 2, new { });
        await Task.Delay(150);
        await server.SendAsync("initialize", 1, new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "grok-shell-owl-agents", version = "1.0.62" }
        });

        var first = await server.ReadLineAsync();
        AssertRpc(first, id: 1);
        Assert.Equal("2025-11-25", first.RootElement.GetProperty("result").GetProperty("protocolVersion").GetString());
        Assert.True(first.RootElement.GetRawText().Length < 4_096);
    }

    [Fact(Timeout = 60_000)]
    public async Task DiscoverResponsePrecedesToolsList()
    {
        await using var server = StdioServer.Start();
        await server.WaitForStderrAsync("Application started");
        await server.SendAsync("tools/list", 2, DiscoverMeta());
        await Task.Delay(150);
        await server.SendAsync("server/discover", 1, DiscoverMeta());

        var first = await server.ReadLineAsync();
        AssertRpc(first, id: 1);
        Assert.Contains("2026-07-28", first.RootElement.GetProperty("result").GetProperty("supportedVersions").EnumerateArray().Select(item => item.GetString()));
    }

    [Fact(Timeout = 60_000)]
    public async Task StatelessToolsListWithoutHandshakeIsAnswered()
    {
        await using var server = StdioServer.Start();
        await server.WaitForStderrAsync("Application started");
        var started = Stopwatch.GetTimestamp();
        await server.SendAsync("tools/list", 2, DiscoverMeta());

        var first = await server.ReadLineAsync();
        AssertRpc(first, id: 2);
        Assert.True(first.RootElement.GetProperty("result").GetProperty("tools").GetArrayLength() > 10);
        Assert.InRange(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 0, 15_000);
    }

    [Fact(Timeout = 60_000)]
    public async Task ParallelHandshakesSucceedAndCancelledStartupExits()
    {
        var elapsed = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => HandshakeOnce()));
        Assert.All(elapsed, ms => Assert.InRange(ms, 0, 15_000));

        using var cancelled = Process.Start(StartInfo()) ?? throw new InvalidOperationException("cancelled server did not start");
        _ = cancelled.StandardOutput.ReadToEndAsync();
        _ = cancelled.StandardError.ReadToEndAsync();
        cancelled.StandardInput.Close();
        var exited = await WaitForExitAsync(cancelled, TimeSpan.FromSeconds(15));
        if (!exited)
            cancelled.Kill(entireProcessTree: true);
        Assert.True(exited, "closing stdin did not stop the server");
    }

    private static async Task<long> HandshakeOnce()
    {
        var started = Stopwatch.GetTimestamp();
        await using var server = StdioServer.Start();
        await server.SendAsync("initialize", 1, new
        {
            protocolVersion = "2025-03-26",
            capabilities = new { },
            clientInfo = new { name = "parallel-handshake", version = "1" }
        });
        var line = await server.ReadLineAsync();
        AssertRpc(line, id: 1);
        return (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static void AssertRpc(JsonDocument document, int id)
    {
        Assert.Equal("2.0", document.RootElement.GetProperty("jsonrpc").GetString());
        Assert.Equal(id, document.RootElement.GetProperty("id").GetInt32());
        Assert.True(document.RootElement.TryGetProperty("result", out _));
    }

    private static object DiscoverMeta() => new
    {
        _meta = new Dictionary<string, object?>
        {
            ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
            ["io.modelcontextprotocol/clientInfo"] = new { name = "discover-test", version = "1" },
            ["io.modelcontextprotocol/clientCapabilities"] = new { }
        }
    };

    private static ProcessStartInfo StartInfo() => new()
    {
        FileName = "dotnet",
        Arguments = ServerDll,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    };

    private static async Task<bool> WaitForExitAsync(Process process, TimeSpan timeout)
    {
        using var timeoutSource = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private sealed class StdioServer : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly StreamReader _stdout;
        private readonly List<string> _stdoutLines = [];
        private readonly StringBuilder _stderr = new();
        private readonly Task _stderrDrain;

        private StdioServer(Process process)
        {
            _process = process;
            _stdout = process.StandardOutput;
            _stderrDrain = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    lock (_stderr) _stderr.AppendLine(line);
                }
            });
        }

        public async Task WaitForStderrAsync(string text)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!timeout.IsCancellationRequested)
            {
                lock (_stderr)
                {
                    if (_stderr.ToString().Contains(text, StringComparison.Ordinal))
                        return;
                }
                await Task.Delay(20, timeout.Token);
            }
            throw new TimeoutException(text);
        }

        public IReadOnlyList<string> StdoutLines
        {
            get { lock (_stdoutLines) return [.. _stdoutLines]; }
        }

        public static StdioServer Start()
        {
            var process = Process.Start(StartInfo()) ?? throw new InvalidOperationException("server did not start");
            return new StdioServer(process);
        }

        public Task SendAsync(string method, int? id, object parameters)
        {
            var payload = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method,
                ["params"] = JsonSerializer.SerializeToNode(parameters, parameters.GetType())
            };
            if (id is not null)
                payload["id"] = id;
            return _process.StandardInput.WriteLineAsync(payload.ToJsonString());
        }

        public async Task<JsonDocument> ReadLineAsync()
        {
            var line = await ReadRawLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(string.IsNullOrWhiteSpace(line));
            lock (_stdoutLines) _stdoutLines.Add(line!);
            return JsonDocument.Parse(line);
        }

        private async Task<string?> ReadRawLineAsync()
        {
            var builder = new StringBuilder();
            var buffer = new char[1];
            while (true)
            {
                var read = await _stdout.ReadAsync(buffer.AsMemory(0, 1));
                if (read == 0)
                    return builder.Length == 0 ? null : builder.ToString();
                if (buffer[0] == '\n')
                    return builder.ToString().TrimEnd('\r');
                builder.Append(buffer[0]);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _ = Task.Run(async () =>
                {
                    var buffer = new char[4096];
                    while (await _stdout.ReadAsync(buffer) > 0)
                    {
                    }
                });
                _process.StandardInput.Close();
                if (!_process.HasExited && !await WaitForExitAsync(_process, TimeSpan.FromSeconds(10)))
                    _process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree: true);
            }
            finally
            {
                _process.Dispose();
                try { await _stderrDrain; } catch (IOException) { }
            }
        }
    }
}
