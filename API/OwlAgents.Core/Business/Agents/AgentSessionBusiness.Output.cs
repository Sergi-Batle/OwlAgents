using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Validators;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Agents.Todos;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

public sealed partial class AgentSessionBusiness
{
    public async Task<GetSessionsRs> GetSessionsAsync(GetSessionsRq rq, CancellationToken ct = default)
    {
        var machineId = string.IsNullOrWhiteSpace(rq.MachineId) ? null : rq.MachineId.Trim();
        var workspaceId = string.IsNullOrWhiteSpace(rq.WorkspaceId) ? null : rq.WorkspaceId.Trim();
        if (rq.Offset < 0 || rq.Offset > 1_000_000) throw new ArgumentOutOfRangeException(nameof(rq.Offset));
        if (rq.Limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(rq.Limit));
        if (rq.OnlyUnassigned && workspaceId is not null)
            throw new ArgumentException("WorkspaceId and OnlyUnassigned cannot be combined.");
        if (workspaceId is { Length: > 128 }) throw new ArgumentException("WorkspaceId is too long.");
        if (rq.Limit is null && (rq.Offset != 0 || workspaceId is not null || rq.OnlyUnassigned ||
                                 rq.AgentsGroupID is not null))
            throw new ArgumentException("Limit is required for filtered or offset session searches.");

        await using var conn = await _factory.OpenAsync(ct);
        if (rq.AgentsGroupID is not null && !await AgentGroupSchema.IsAvailableAsync(conn, null, ct))
            throw AgentsGroupBusiness.Unavailable();
        if (rq.Limit is { } limit)
        {
            var page = await _sessions.ListPageAsync(conn, CurrentOwner, machineId, workspaceId,
                rq.OnlyUnassigned, rq.IncludeCompleted, rq.IncludeContent, rq.Offset, limit, ct,
                rq.AgentsGroupID);
            return new GetSessionsRs { Sessions = page.Sessions, Total = page.Total };
        }
        var all = await _sessions.ListAsync(conn, CurrentOwner, machineId, rq.IncludeCompleted, ct);
        return new GetSessionsRs { Sessions = all, Total = all.Count };
    }

    public async Task<GetSessionOutputRs> GetSessionOutputAsync(GetSessionOutputRq rq, CancellationToken ct = default)
        => await ReadSessionOutputAsync(rq, includeDetails: rq.IncludeSessionDetails, includeUsage: true, ct);

    // Internal streaming projection: public REST output continues to include full session details.
    public Task<GetSessionOutputRs> GetSessionStreamOutputAsync(GetSessionOutputRq rq, CancellationToken ct = default)
        => ReadSessionOutputAsync(rq, includeDetails: false, includeUsage: false, ct);

    private Task<GetSessionOutputRs> ReadSessionOutputAsync(GetSessionOutputRq rq,
        bool includeDetails, bool includeUsage, CancellationToken ct)
        => _outputReader.ReadAsync(rq, includeDetails, includeUsage, ct);

    public async Task<ListAgentQuestionsRs> ListQuestionsAsync(ListAgentQuestionsRq rq, CancellationToken ct = default)
    {
        var session = await RequireOwnedSession(rq.InternalSessionId, ct);
        var questions = _questions?.List(session.InternalSessionId, rq.IncludeResolved) ?? [];
        return new ListAgentQuestionsRs { Questions = questions.ToList() };
    }

    public async Task<AnswerAgentQuestionRs> AnswerQuestionAsync(AnswerAgentQuestionRq rq, CancellationToken ct = default)
    {
        var session = await RequireOwnedSession(rq.InternalSessionId, ct);
        var coordinator = RequireQuestions();
        return coordinator.Answer(session.InternalSessionId, rq);
    }

    public async Task<AnswerAgentQuestionRs> CancelQuestionAsync(CancelAgentQuestionRq rq, CancellationToken ct = default)
    {
        var session = await RequireOwnedSession(rq.InternalSessionId, ct);
        var coordinator = RequireQuestions();
        return coordinator.Cancel(session.InternalSessionId, rq);
    }

    private async Task<AgentSessionData> RequireOwnedSession(string? internalSessionId, CancellationToken ct)
    {
        var internalId = (internalSessionId ?? "").Trim();
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        await using var conn = await _factory.OpenAsync(ct);
        return EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalId, ct));
    }

    private IAgentQuestionCoordinator RequireQuestions() =>
        _questions ?? throw new InvalidOperationException("El coordinador de preguntas no esta registrado.");

    private List<AgentQuestionData> ListPendingQuestions(string internalSessionId) =>
        _questions?.List(internalSessionId, includeResolved: false).ToList() ?? [];

    public async Task<GetSessionFileChangesRs> GetSessionFileChangesAsync(GetSessionFileChangesRq rq, CancellationToken ct = default)
    {
        var internalId = (rq.InternalSessionId ?? "").Trim();
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        await using var conn = await _factory.OpenAsync(ct);
        EnsureOwned(await _sessions.GetByInternalIdAsync(conn, internalId, ct));
        return new GetSessionFileChangesRs { Changes = await _sessions.ListFileChangesAsync(conn, internalId, ct) };
    }

    public async Task PublishSessionFileChangesAsync(string internalSessionId, string sourceEventId,
        IEnumerable<SessionFileChangePayload> changes, string? cwd = null, CancellationToken ct = default)
    {
        var sessionId = (internalSessionId ?? "").Trim();
        var eventId = (sourceEventId ?? "").Trim();
        if (sessionId.Length == 0 || eventId.Length == 0) return;
        var normalized = changes.Select(change => SessionFileChangeNormalizer.Normalize(change.Path, change.Kind, change.Diff, cwd)).ToList();
        if (normalized.Count == 0) return;
        await using var conn = await _factory.OpenAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            for (var i = 0; i < normalized.Count; i++)
            {
                var payload = System.Text.Json.JsonSerializer.Serialize(normalized[i]);
                await _sessions.AppendOutputAsync(conn, tx, sessionId, $"{eventId}:{i}", "files", payload, DateTime.UtcNow, ct);
            }
            await tx.CommitAsync(ct);
            _outputSignal.Pulse(sessionId);
        }
        catch { await tx.RollbackAsync(ct); throw; }
    }
}
