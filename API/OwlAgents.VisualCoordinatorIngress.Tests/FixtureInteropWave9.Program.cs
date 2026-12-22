using System.Diagnostics;
using System.Text;
using System.Text.Json;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

namespace OwlAgents.VisualCoordinatorIngress.Tests.InteropWave9;

internal static class FixtureInteropWave9Program
{
    internal static async Task<int> Main(string[] args)
    {
        if (!OperatingSystem.IsWindows()) return 2;
        if (args.Length == 2 && args[0] == "--self-test")
            return await FixtureInteropWave9Tests.Run(args[1]);
        if (!args.SequenceEqual(new[] { "--host", "--fixture-only", "--private-stdio" }) ||
            !Console.IsInputRedirected || !Console.IsOutputRedirected || !Console.IsErrorRedirected) return 2;
        return await Host();
    }

    private static async Task<int> Host()
    {
        using var output = new PrivateOutput();
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true), false, 1024, leaveOpen: true);
        using var process = Process.GetCurrentProcess();
        FixtureInteropWave9Host? host = null;
        using var stop = new CancellationTokenSource();
        Task watcher = Task.CompletedTask;
        var reason = "EOF"; var exit = 0; string? responseId = null;
        var lastControl = Stopwatch.GetTimestamp();
        string? terminalReason = null;
        try
        {
            using var init = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await output.Send("ready", null, new { processId = process.Id, processCreatedUtc = process.StartTime.ToUniversalTime() }, init.Token);
            var line = await Protocol.ReadLine(input, init.Token);
            if (line is null) { exit = 2; reason = "EOF"; }
            else
            {
                using var first = Protocol.Parse(line); responseId = Protocol.Id(first.RootElement);
                host = FixtureInteropWave9Host.Create(first.RootElement);
                await host.Initialize(); // retain ownership even if partial startup needs cleanup
                lastControl = Stopwatch.GetTimestamp();
                watcher = Watch();
                await output.Send("provisioned", responseId, host.Bootstrap(), stop.Token);
                host.ForgetBootstrap(); responseId = null;
                var ids = new HashSet<string>(StringComparer.Ordinal) { Protocol.Id(first.RootElement) };
                while (true)
                {
                    line = await Protocol.ReadLine(input, stop.Token);
                    if (line is null) { reason = "EOF"; break; }
                    using var command = Protocol.Parse(line);
                    var root = command.RootElement;
                    var candidateId = Protocol.Id(root);
                    if (host.IsCredentialText(candidateId)) throw new InvalidDataException(); // never echo a misplaced secret as correlation id
                    responseId = candidateId;
                    if (ids.Count >= 1024 || !ids.Add(responseId)) throw new InvalidDataException();
                    var op = Protocol.Text(root, "op");
                    if (!Protocol.Shape(root, op == "revoke" ? ["schema", "op", "id", "slot"] : ["schema", "op", "id"])) throw new InvalidDataException();
                    Volatile.Write(ref lastControl, Stopwatch.GetTimestamp());
                    if (op == "shutdown") { reason = "SHUTDOWN"; break; }
                    if (op == "ping") await output.Send("pong", responseId, new { remainingMs = Remaining() }, stop.Token);
                    else if (op == "inspect") { host.Sweep(); await output.Send("status", responseId, new { runs = host.Status() }, stop.Token); }
                    else if (op == "revoke") await output.Send("revoked", responseId, host.Revoke(Protocol.Text(root, "slot")), stop.Token);
                    else throw new InvalidDataException();
                    responseId = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            reason = terminalReason ?? "INIT_TIMEOUT";
            exit = reason == "INIT_TIMEOUT" ? 2 : reason == "HOST_FAILURE" ? 1 : 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or DecoderFallbackException)
        {
            reason = "INVALID_INPUT"; exit = 1;
            await Error("INVALID_INPUT");
        }
        catch (Exception)
        {
            reason = "HOST_FAILURE"; exit = 1;
            await Error("HOST_FAILURE");
        }
        finally
        {
            stop.Cancel(); await watcher;
            var closed = host is null;
            try { if (host is not null) { await host.DisposeAsync(); closed = host.ListenerClosed; } }
            catch { closed = false; exit = 1; reason = "CLEANUP_FAILED"; }
            try
            {
                using var flush = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await output.Send("stopped", responseId, new { reason, listenerClosed = closed, runs = host?.Status() ?? [] }, flush.Token);
            }
            catch { exit = 1; }
        }
        return exit;

        int Remaining() => host is null ? 0 : Math.Max(0, host.TtlMs - (int)Stopwatch.GetElapsedTime(host.StartedTimestamp).TotalMilliseconds);
        async Task Error(string code)
        {
            try { using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await output.Send("error", responseId, new { code, terminal = true }, limit.Token); }
            catch { }
        }
        async Task Watch()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    host!.Sweep();
                    var expired = Remaining() <= 0;
                    var idle = Stopwatch.GetElapsedTime(Volatile.Read(ref lastControl)).TotalMilliseconds >= Protocol.ControlTimeoutMs;
                    if (expired || idle)
                    {
                        terminalReason = expired ? "LEASE_EXPIRED" : "CONTROL_TIMEOUT";
                        stop.Cancel(); return;
                    }
                    await Task.Delay(25, stop.Token);
                }
            }
            catch (OperationCanceledException) { }
            catch { terminalReason = "HOST_FAILURE"; stop.Cancel(); }
        }
    }
}
