using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>
/// Keeps the stdio handshake response ahead of any other stdout write.
/// </summary>
/// <remarks>
/// The C# SDK handles JSON-RPC requests concurrently and holds the stdout send lock for the
/// whole write and flush. A measured <c>tools/list</c> payload for this server is about 141 KB.
/// Grok sends <c>tools/list</c> before <c>initialize</c> has completed; on this machine that write
/// fits in the default pipe and becomes the first stdout line if it reaches <c>SendMessageAsync</c>
/// first. A client that does not accept that line as the handshake then stops draining, and the
/// initialize response cannot be written. This filter does not change JSON-RPC payloads or the
/// HTTP host. It delays non-handshake stdout writes until <c>initialize</c> or <c>server/discover</c>
/// has been flushed. Host shutdown cancels the wait so a client that closes stdin cannot stick
/// the process on a write that will never be released.
/// A 2026-07-28 client in auto mode sends <c>server/discover</c> to a throwaway probe process and
/// then talks to a fresh process with stateless requests only, so no handshake ever arrives there.
/// When a non-handshake request comes in with no handshake pending, the gate opens after
/// <see cref="HandshakeGrace"/> unless a handshake shows up in the meantime.
/// </remarks>
internal sealed class StdioHandshakeGate : IHostedService
{
    private static readonly string[] HandshakeMethods = ["initialize", "server/discover"];
    internal static readonly TimeSpan HandshakeGrace = TimeSpan.FromSeconds(1);

    private readonly ConcurrentDictionary<string, byte> _pendingHandshakeIds = new(StringComparer.Ordinal);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _shutdown = new();
    private int _graceStarted;

    internal void Register(IMcpMessageFilterBuilder filters)
    {
        filters.AddIncomingFilter(next => (context, cancellationToken) => OnIncoming(next, context, cancellationToken));
        filters.AddOutgoingFilter(next => (context, cancellationToken) => OnOutgoing(next, context, cancellationToken));
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdown.Cancel();
        return Task.CompletedTask;
    }

    private Task OnIncoming(McpMessageHandler next, MessageContext context, CancellationToken cancellationToken)
    {
        if (context.JsonRpcMessage is JsonRpcRequest request)
        {
            if (IsHandshakeMethod(request.Method))
                _pendingHandshakeIds[request.Id.ToString()] = 0;
            else if (!_ready.Task.IsCompleted && _pendingHandshakeIds.IsEmpty && Interlocked.Exchange(ref _graceStarted, 1) == 0)
                _ = ReleaseAfterGraceAsync();
        }

        return next(context, cancellationToken);
    }

    private async Task ReleaseAfterGraceAsync()
    {
        try
        {
            await Task.Delay(HandshakeGrace, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        ReleaseIfIdle();
    }

    private async Task OnOutgoing(McpMessageHandler next, MessageContext context, CancellationToken cancellationToken)
    {
        var message = context.JsonRpcMessage;
        var handshakeResponse = IsPendingHandshakeResponse(message);
        if (!handshakeResponse)
            await WaitUntilHandshakeFlushedAsync(cancellationToken).ConfigureAwait(false);

        await next(context, cancellationToken).ConfigureAwait(false);

        if (handshakeResponse && message is JsonRpcMessageWithId withId && _pendingHandshakeIds.TryRemove(withId.Id.ToString(), out _))
            ReleaseIfIdle();
    }

    private async Task WaitUntilHandshakeFlushedAsync(CancellationToken cancellationToken)
    {
        if (_ready.Task.IsCompleted)
            return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _ready.Task.WaitAsync(linked.Token).ConfigureAwait(false);
    }

    private bool IsPendingHandshakeResponse(JsonRpcMessage message) =>
        message is JsonRpcMessageWithId withId && _pendingHandshakeIds.ContainsKey(withId.Id.ToString());

    private static bool IsHandshakeMethod(string method)
    {
        foreach (var candidate in HandshakeMethods)
        {
            if (string.Equals(candidate, method, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private void ReleaseIfIdle()
    {
        if (_pendingHandshakeIds.IsEmpty)
            _ready.TrySetResult();
    }
}
