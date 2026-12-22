using System.Net.WebSockets;

namespace OwlAgents.Api.Agents;

public static class VisualFrameSocket
{
    internal static async Task RunAsync(HttpContext http, SyntheticVisualSocketBroker broker,
        SyntheticVisualSocketBroker.Viewer viewer, Func<bool> authorized, CancellationToken stopping)
    {
        // Attach is owned before upgrade, so even an aborted handshake must release its demand.
        WebSocket? socket = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted, stopping);
        try
        {
            socket = await http.WebSockets.AcceptWebSocketAsync();
            var remaining = broker.Remaining(viewer.Run);
            if (remaining <= TimeSpan.Zero) return;
            lifetime.CancelAfter(remaining);
            var sender = SendFrames();
            try
            {
                while (authorized() && broker.CanView(viewer))
                {
                    var message = await SocketWire.Receive(socket, 4096, lifetime.Token);
                    if (message is null) break;
                    if (message.Value.Type != WebSocketMessageType.Text || !authorized())
                        throw new InvalidDataException();
                    using var json = SocketWire.Json(message.Value.Bytes);
                    if (!broker.Control(viewer, json.RootElement)) throw new InvalidDataException();
                }
            }
            finally { lifetime.Cancel(); await sender; }

            async Task SendFrames()
            {
                try
                {
                    while (!lifetime.IsCancellationRequested)
                    {
                        if (!authorized() || !broker.CanView(viewer))
                        {
                            await SocketWire.SendJson(socket, new { op = "state", streamState = "DENIED_CAPTURE", reason = "CAPTURE_REVOKED" }, lifetime.Token);
                            return;
                        }
                        var send = broker.SendPending(viewer, socket, authorized, lifetime.Token);
                        if (send is not null) await send;
                        else
                        {
                            var stale = broker.SendStale(viewer, socket, authorized, lifetime.Token);
                            if (stale is not null) await stale;
                        }
                        // Polling also observes host/config revocation and expiry without needing another client message.
                        await Task.Delay(20, lifetime.Token);
                        while (viewer.Signal.Reader.TryRead(out _)) { }
                    }
                }
                catch (OperationCanceledException) { }
                catch (WebSocketException) { }
                finally { lifetime.Cancel(); }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Text.Json.JsonException or OperationCanceledException or WebSocketException) { }
        finally
        {
            broker.Detach(viewer);
            if (socket is not null)
            {
                await SocketWire.Close(socket);
                socket.Dispose();
            }
        }
    }
}
