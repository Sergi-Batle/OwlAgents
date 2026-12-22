using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace OwlAgents.VisualEndToEnd.Tests;

internal static class Check
{
    internal static void That(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
    internal static void Equal<T>(T expected, T actual, string message) => That(EqualityComparer<T>.Default.Equals(expected, actual), $"{message}: expected {expected}, actual {actual}");
    internal static async Task Until(Func<bool> predicate, int milliseconds = 4000)
    {
        var watch = Stopwatch.StartNew();
        while (!predicate()) { That(watch.ElapsedMilliseconds < milliseconds, "condition timed out"); await Task.Delay(10); }
    }
}

internal sealed record WireMessage(WebSocketMessageType Type, byte[] Bytes)
{
    internal JsonDocument Json() => JsonDocument.Parse(Bytes);
}

// Exactly one background receive per socket. Negative windows never cancel ReceiveAsync (which
// would abort a ClientWebSocket and turn "no frames" into a misleading transport shutdown).
internal sealed class SocketPeer : IAsyncDisposable
{
    private readonly ClientWebSocket _socket;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<WireMessage> _messages = Channel.CreateUnbounded<WireMessage>();
    private readonly Task _pump;
    private int _binary, _disposed;
    internal int BinaryCount => Volatile.Read(ref _binary);
    internal SocketPeer(ClientWebSocket socket) { _socket = socket; _pump = Pump(); }
    internal Task Json(object value) => Send(JsonSerializer.SerializeToUtf8Bytes(value), WebSocketMessageType.Text);
    internal Task Frame(byte[] value) => Send(value, WebSocketMessageType.Binary);
    private async Task Send(byte[] value, WebSocketMessageType type)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await _socket.SendAsync(value.AsMemory(), type, true, timeout.Token);
    }
    internal async Task<WireMessage> Next(int milliseconds = 4000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        return await _messages.Reader.ReadAsync(timeout.Token);
    }
    internal async Task<WireMessage> Control(string op, int milliseconds = 4000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        while (true)
        {
            var message = await _messages.Reader.ReadAsync(timeout.Token);
            Check.Equal(WebSocketMessageType.Text, message.Type, "control is WS text");
            using var json = message.Json();
            if (json.RootElement.GetProperty("op").GetString() == op) return message;
        }
    }
    internal async Task ClosedWithoutBinary(int milliseconds = 4000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        while (await _messages.Reader.WaitToReadAsync(timeout.Token))
        {
            while (_messages.Reader.TryRead(out var message))
            {
                Check.That(message.Type != WebSocketMessageType.Binary, "no binary after revocation/closure boundary");
                if (message.Type == WebSocketMessageType.Close) return;
            }
        }
    }
    internal async Task RevokedWithoutBinary()
    {
        using var timeout = new CancellationTokenSource(4000);
        while (await _messages.Reader.WaitToReadAsync(timeout.Token))
        {
            while (_messages.Reader.TryRead(out var message))
            {
                Check.That(message.Type != WebSocketMessageType.Binary, "revocation never sends another frame");
                if (message.Type == WebSocketMessageType.Close) return;
                using var json = message.Json();
                Check.Equal("state", json.RootElement.GetProperty("op").GetString()!, "revoked control op");
                Check.Equal("DENIED_CAPTURE", json.RootElement.GetProperty("streamState").GetString()!, "revoked state");
                Check.Equal("CAPTURE_REVOKED", json.RootElement.GetProperty("reason").GetString()!, "revoked reason");
            }
        }
    }
    internal async Task NoMessage(int milliseconds = 180)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        try
        {
            var message = await _messages.Reader.ReadAsync(timeout.Token);
            throw new InvalidOperationException("unexpected WS message: " + message.Type);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }
    internal void Kill() => _socket.Abort(); // Only this fixture's producer socket, never an OS process.
    private async Task Pump()
    {
        try
        {
            var buffer = new byte[8192];
            while (!_stop.IsCancellationRequested)
            {
                using var bytes = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _stop.Token);
                    bytes.Write(buffer, 0, result.Count);
                    Check.That(bytes.Length <= 1024 * 1024, "bounded fixture receive");
                } while (!result.EndOfMessage && result.MessageType != WebSocketMessageType.Close);
                if (result.MessageType == WebSocketMessageType.Binary) Interlocked.Increment(ref _binary);
                await _messages.Writer.WriteAsync(new(result.MessageType, bytes.ToArray()), _stop.Token);
                if (result.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        finally { _messages.Writer.TryComplete(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); _socket.Abort();
        await _pump;
        _socket.Dispose(); _stop.Dispose();
    }
}

internal sealed record SseMessage(string Event, JsonElement Data);
internal sealed class SsePeer : IAsyncDisposable
{
    private readonly HttpResponseMessage _response;
    private readonly StreamReader _reader;
    private int _disposed;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<SseMessage> _events = Channel.CreateUnbounded<SseMessage>();
    private readonly Task _pump;
    internal SsePeer(HttpResponseMessage response, Stream stream)
    {
        _response = response; _reader = new(stream); _pump = Pump();
    }
    internal async Task<SseMessage> Next(int milliseconds = 4000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        return await _events.Reader.ReadAsync(timeout.Token);
    }
    internal async Task EndWithoutEntity(int milliseconds = 4000)
    {
        using var timeout = new CancellationTokenSource(milliseconds);
        while (await _events.Reader.WaitToReadAsync(timeout.Token))
            while (_events.Reader.TryRead(out var message))
                Check.That(message.Event is not ("worker" or "run" or "window" or "tab"), "revoked SSE cannot emit entities");
    }
    private async Task Pump()
    {
        try
        {
            var name = ""; var data = "";
            while (await _reader.ReadLineAsync(_stop.Token) is { } line)
            {
                if (line.StartsWith("event: ")) name = line[7..];
                else if (line.StartsWith("data: ")) data = line[6..];
                else if (line.Length == 0 && name.Length > 0)
                {
                    using var json = JsonDocument.Parse(data);
                    await _events.Writer.WriteAsync(new(name, json.RootElement.Clone()), _stop.Token);
                    name = data = "";
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { }
        finally { _events.Writer.TryComplete(); }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Cancel(); _response.Dispose();
        await _pump; _reader.Dispose(); _stop.Dispose();
    }
}
