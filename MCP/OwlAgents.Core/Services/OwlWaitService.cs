using System.Diagnostics;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Services;

/// <summary>
/// Adaptador del coordinador de esperas durables de OwlAgents.Api. Nunca posee la sesion ni
/// mantiene un waiter de larga vida dentro del proceso MCP: el waitId y eventos viven en SQL.
/// </summary>
public sealed class OwlWaitService(IOwlApiClient api)
{
    private const string Base = "api/v1/agents/waits";

    public Task<RegisterAgentWaitResult> RegisterAsync(
        string? idempotencyKey, string? poolId, AgentWaitMemberInput[] members,
        int inactivitySeconds, int deadlineSeconds, string? clientKind, CancellationToken ct)
    {
        if (members is not { Length: >= 1 and <= 16 })
            throw new ArgumentException("Specify 1..16 session members.", nameof(members));
        if (members.Any(member => string.IsNullOrWhiteSpace(member.InternalSessionId) ||
              (member.AfterSeq is null && string.IsNullOrWhiteSpace(member.TurnRef))))
            throw new ArgumentException("Every member needs internalSessionId and afterSeq or turnRef.", nameof(members));
        return api.PostAsync<RegisterAgentWaitRq, RegisterAgentWaitResult>(
            Base + "/register",
            new RegisterAgentWaitRq(idempotencyKey, poolId, members,
                inactivitySeconds, deadlineSeconds, clientKind),
            ct);
    }

    public async Task<AgentWaitResult> ResultAsync(
        string waitId, long afterEventId, int maxEvents, int waitSeconds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(waitId)) throw new ArgumentException("waitId is required.");
        if (afterEventId < 0) throw new ArgumentOutOfRangeException(nameof(afterEventId));
        if (maxEvents is < 1 or > 500) throw new ArgumentOutOfRangeException(nameof(maxEvents));
        if (waitSeconds is < 0 or > 25) throw new ArgumentOutOfRangeException(nameof(waitSeconds));

        var watch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = await api.PostAsync<GetAgentWaitResultRq, AgentWaitResult>(
                Base + "/result", new GetAgentWaitResultRq(waitId, afterEventId, maxEvents), ct);
            if (waitSeconds == 0 || current.Wait?.IsTerminal == true ||
                current.Wait?.WaitingForInput == true ||
                current.HasMoreEvents || current.Events is { Count: > 0 })
                return current with { RetryAfterSeconds = 10 };
            var remaining = TimeSpan.FromSeconds(waitSeconds) - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
                return current with { TimedOut = true, RetryAfterSeconds = 10 };
            await Task.Delay(remaining < TimeSpan.FromSeconds(2) ? remaining : TimeSpan.FromSeconds(2), ct);
        }
    }

    public Task<CancelAgentWaitResult> CancelAsync(string waitId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(waitId)) throw new ArgumentException("waitId is required.");
        return api.PostAsync<CancelAgentWaitRq, CancelAgentWaitResult>(
            Base + "/cancel", new CancelAgentWaitRq(waitId), ct);
    }
}
