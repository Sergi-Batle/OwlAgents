using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using OwlAgents.Contracts.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.Agents;

// Read projection shared by REST and SSE, with ownership checked on every request.
public sealed class AgentSessionOutputReader(IAgentDbConnectionFactory factory, AgentSessionDatabase sessions,
    AgentSessionAuxDatabase usage, IAgentCallerContext caller, IAgentQuestionCoordinator? questions = null)
{
    public async Task<GetSessionOutputRs> ReadAsync(GetSessionOutputRq rq,
        bool includeDetails, bool includeUsage, CancellationToken ct)
    {
        var id = (rq.InternalSessionId ?? "").Trim();
        if (id.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        await using var conn = await factory.OpenAsync(ct);
        var session = await sessions.GetByInternalIdAsync(conn, id, ct, summary: !includeDetails);
        if (session is not null && !string.Equals(session.OwnerUserId, caller.OwnerUserId, StringComparison.OrdinalIgnoreCase))
            session = null;
        var output = session is null ? [] : await sessions.ListOutputAsync(conn, id, rq.AfterSeq, rq.MaxLines, ct);
        var pending = session is null ? [] : questions?.List(id, includeResolved: false).ToList() ?? [];
        return new GetSessionOutputRs
        {
            Output = output,
            LastSeq = output.Count > 0 ? output[^1].Seq : rq.AfterSeq,
            Session = session,
            UsageSummary = session is null || !includeUsage || rq.KnownUsageThroughSeq == session.LastSeq
                ? null : await usage.GetUsageSummaryAsync(conn, id, ct),
            WaitingForInput = pending.Count > 0,
            PendingQuestions = pending
        };
    }
}
