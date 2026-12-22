using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Mcp.Cloud;

// A scoped guard at the actual backend boundary. It covers idempotent replays, task conflict
// handling, and every iteration of the existing wait loop, not just tools/list visibility.
internal sealed class CloudApiClient(CloudOptions options, IOwlApiClient inner) : IOwlApiClient
{
    private const string Agents = "api/v1/agents/";
    private Task<GetAgentWorkspacesRs>? workspaces;
    private Task<GetAgentConfigsRs>? configs;
    private readonly object catalogSync = new();
    private readonly HashSet<string> progressed = new(StringComparer.Ordinal);
    internal bool SawProgress(string id) { lock (progressed) return progressed.Contains(id); }

    public async Task<TResponse> GetAsync<TResponse>(string path, CancellationToken cancellationToken)
    {
        if (path == Agents + "workspaces")
            return Cast<TResponse>(new GetAgentWorkspacesRs((await Workspaces(cancellationToken)).Workspaces));
        if (path is Agents + "providers/capabilities" or Agents + "machines")
            return await Read(() => inner.GetAsync<TResponse>(path, cancellationToken));
        const string prefix = Agents + "sessions/";
        var end = path.IndexOf("/usage?", StringComparison.Ordinal);
        if (!path.StartsWith(prefix, StringComparison.Ordinal) || end <= prefix.Length)
            throw new CloudAccessException("Backend route is not allowed.");
        var id = Uri.UnescapeDataString(path[prefix.Length..end]);
        await RequireSession(id, cancellationToken);
        return await Read(() => inner.GetAsync<TResponse>(path, cancellationToken));
    }

    public async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken)
    {
        switch (path, body)
        {
            case ("api/agents/configs/search", GetAgentConfigsRq):
                return Cast<TResponse>(await Configs(cancellationToken));
            case (Agents + "providers", GetAgentProvidersRq):
                return await Read(() => inner.PostAsync<TRequest, TResponse>(path, body, cancellationToken));
            case (Agents + "llmtypes", GetLlmTypesRq):
            {
                var result = await Read(() => inner.PostAsync<TRequest, GetLlmTypesRs>(path, body, cancellationToken));
                var allowedModels = (await Configs(cancellationToken)).Agents!.Select(agent => agent.LlmTypeID).ToHashSet();
                return Cast<TResponse>(result with { LlmTypes = (result.LlmTypes ?? []).Where(model => allowedModels.Contains(model.LlmTypeID)).ToArray() });
            }
            case (Agents + "sessions/search", GetSessionsRq request):
            {
                // Legacy restricted mode must filter the full owner catalog before paging.
                // The personal FullAccess mode bypasses this adapter entirely.
                var raw = await Read(() => inner.PostAsync<GetSessionsRq, GetSessionsRs>(path,
                    request with { Limit = null, Offset = 0, WorkspaceId = null, OnlyUnassigned = false },
                    cancellationToken));
                await Workspaces(cancellationToken);
                await Configs(cancellationToken);
                var filtered = (raw.Sessions ?? []).Where(IsAllowedSession);
                if (request.OnlyUnassigned) filtered = filtered.Where(s => s.WorkspaceId is null);
                else if (!string.IsNullOrWhiteSpace(request.WorkspaceId))
                    filtered = filtered.Where(s => s.WorkspaceId == request.WorkspaceId);
                return Cast<TResponse>(new GetSessionsRs(filtered.ToArray()));
            }            case (Agents + "sessions/start", StartSessionRq request):
            {
                if (!string.IsNullOrEmpty(request.Repo) || request.Worktree is not null || request.PromptID is not null)
                    throw new CloudAccessException("Raw paths and library presets are not allowed.");
                await RequireDestination(request.WorkspaceId, request.RelativePath, cancellationToken);
                var allowed = (await Configs(cancellationToken)).Agents!;
                if (!allowed.Any(agent => agent.LlmTypeID == request.LlmTypeID &&
                    string.Equals(agent.ProviderKey, request.Provider, StringComparison.OrdinalIgnoreCase)))
                    throw new CloudAccessException("Agent model is not allowed.");
                var result = await Read(() => inner.PostAsync<TRequest, StartSessionRs>(path, body, cancellationToken));
                RequireAllowedSession(result.Session);
                return Cast<TResponse>(result);
            }
            case (Agents + "sessions/output", GetSessionOutputRq request):
            {
                var result = await Read(() => inner.PostAsync<TRequest, GetSessionOutputRs>(path, body, cancellationToken));
                await Workspaces(cancellationToken);
                await Configs(cancellationToken);
                RequireAllowedSession(result.Session, request.InternalSessionId);
                if ((result.Output ?? []).Any(row => row.Seq > request.AfterSeq && !string.Equals(row.Stream, "user", StringComparison.OrdinalIgnoreCase)))
                    lock (progressed) progressed.Add(request.InternalSessionId);
                return Cast<TResponse>(result);
            }
            case (Agents + "waits/register", RegisterAgentWaitRq request):
            {
                foreach (var member in request.Members)
                    await RequireSession(member.InternalSessionId, cancellationToken);
                return await Read(() => inner.PostAsync<TRequest, TResponse>(path, body, cancellationToken));
            }
            case (Agents + "waits/result", GetAgentWaitResultRq request):
            {
                var result = await Read(() => inner.PostAsync<TRequest, AgentWaitResult>(path, body, cancellationToken));
                if (result.Wait?.Members is null) throw new CloudAccessException("Wait is not available.");
                foreach (var member in result.Wait.Members)
                    await RequireSession(member.InternalSessionId, cancellationToken);
                return Cast<TResponse>(result);
            }
            case (Agents + "waits/cancel", CancelAgentWaitRq request):
            {
                // A wait is scoped to an owner, but restricted mode additionally checks
                // every member's workspace and agent catalog BEFORE cancelling it.
                await PostAsync<GetAgentWaitResultRq, AgentWaitResult>(Agents + "waits/result",
                    new GetAgentWaitResultRq(request.WaitId, 0, 1), cancellationToken);
                return await Read(() => inner.PostAsync<TRequest, TResponse>(path, body, cancellationToken));
            }
            case (Agents + "sessions/questions", ListAgentQuestionsRq request):
                await RequireSession(request.InternalSessionId, cancellationToken);
                break;
            case (Agents + "sessions/questions/answer", AnswerAgentQuestionRq request):
                await RequireSession(request.InternalSessionId, cancellationToken);
                break;
            case (Agents + "sessions/questions/cancel", CancelAgentQuestionRq request):
                await RequireSession(request.InternalSessionId, cancellationToken);
                break;
            case (Agents + "sessions/send", SendSessionMessageRq request):
                await RequireSession(request.InternalSessionId, cancellationToken);
                break;
            case (Agents + "sessions/stop", StopSessionRq request):
                await RequireSession(request.InternalSessionId, cancellationToken);
                break;
            case (Agents + "sessions/file-changes", GetSessionFileChangesRq request):
            {
                var session = await RequireSession(request.InternalSessionId, cancellationToken);
                var result = await Read(() => inner.PostAsync<TRequest, GetSessionFileChangesRs>(path, body, cancellationToken));
                // File changes are metadata, not an unrestricted filesystem read. Suppress rows
                // whose reported path is outside the authorized destination; never open files.
                return Cast<TResponse>(result with { Changes = (result.Changes ?? []).Where(change =>
                    IsInsideSession(session, change.Path)).Select(change => change with
                    {
                        Path = Path.GetRelativePath(session.Worktree ?? session.Repo,
                            Path.GetFullPath(Path.IsPathRooted(change.Path) ? change.Path : Path.Combine(session.Worktree ?? session.Repo, change.Path)))
                    }).ToArray() });
            }
            default:
                throw new CloudAccessException("Backend route is not allowed.");
        }
        return await Read(() => inner.PostAsync<TRequest, TResponse>(path, body, cancellationToken));
    }

    public Task PutAsync<TRequest>(string path, TRequest body, CancellationToken cancellationToken) =>
        throw new CloudAccessException("Backend writes on this route are not allowed.");

    internal async Task RequireDestination(string? workspaceId, string? relativePath, CancellationToken cancellationToken)
    {
        options.RequireWorkspace(workspaceId);
        CloudOptions.ValidateRelativePath(relativePath);
        var workspace = (await Workspaces(cancellationToken)).Workspaces!.SingleOrDefault(item => item.WorkspaceId == workspaceId)
            ?? throw new CloudAccessException("Workspace is not available.");
        var root = workspace.RootPath;
        var target = string.IsNullOrEmpty(relativePath) ? root : Path.Combine(root, relativePath);
        if (!SafeDirectory(root, target))
            throw new CloudAccessException("Workspace destination must be a local existing directory without links or reparse points.");
    }

    private async Task<AgentSessionData> RequireSession(string id, CancellationToken cancellationToken)
    {
        var response = await PostAsync<GetSessionOutputRq, GetSessionOutputRs>(Agents + "sessions/output",
            new GetSessionOutputRq { InternalSessionId = id, AfterSeq = long.MaxValue, MaxLines = 1 }, cancellationToken);
        return response.Session!;
    }

    private Task<GetAgentWorkspacesRs> Workspaces(CancellationToken cancellationToken)
    { lock (catalogSync) return workspaces ??= LoadWorkspaces(cancellationToken); }
    private async Task<GetAgentWorkspacesRs> LoadWorkspaces(CancellationToken cancellationToken)
    {
        var result = await Read(() => inner.GetAsync<GetAgentWorkspacesRs>(Agents + "workspaces", cancellationToken));
        return result with { Workspaces = (result.Workspaces ?? []).Where(w =>
            w.IsEnabled && options.WorkspaceIds.Contains(w.WorkspaceId)).ToArray() };
    }

    private Task<GetAgentConfigsRs> Configs(CancellationToken cancellationToken)
    { lock (catalogSync) return configs ??= LoadConfigs(cancellationToken); }
    private async Task<GetAgentConfigsRs> LoadConfigs(CancellationToken cancellationToken)
    {
        var result = await Read(() => inner.PostAsync<GetAgentConfigsRq, GetAgentConfigsRs>("api/agents/configs/search", new(), cancellationToken));
        return result with { Agents = (result.Agents ?? []).Where(agent => options.AgentIds.Contains(agent.AgentConfigID)).ToArray() };
    }

    private bool IsAllowedSession(AgentSessionData session)
    {
        if (session.OwnerUserId != options.BackendOwner || session.WorkspaceId is null ||
            !options.WorkspaceIds.Contains(session.WorkspaceId) ||
            configs?.IsCompletedSuccessfully != true || !configs.Result.Agents!.Any(agent =>
                agent.LlmTypeID == session.LlmTypeID && string.Equals(agent.ProviderKey, session.Provider, StringComparison.OrdinalIgnoreCase))) return false;
        var workspace = workspaces?.IsCompletedSuccessfully == true
            ? workspaces.Result.Workspaces!.SingleOrDefault(w => w.WorkspaceId == session.WorkspaceId) : null;
        return workspace is not null && SafeDirectory(workspace.RootPath, session.Repo) &&
            (session.Worktree is null || SafeDirectory(workspace.RootPath, session.Worktree));
    }

    private void RequireAllowedSession(AgentSessionData? session, string? expectedId = null)
    {
        if (session is null || (expectedId is not null && session.InternalSessionId != expectedId) || !IsAllowedSession(session))
            throw new CloudAccessException("Session is not available to this caller.");
    }

    private static bool IsInsideSession(AgentSessionData session, string path)
    {
        try
        {
            var root = Path.GetFullPath(session.Worktree ?? session.Repo);
            var candidate = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
            return Inside(root, candidate);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
    }

    private static bool Inside(string root, string target) => string.Equals(root, target, StringComparison.OrdinalIgnoreCase) ||
        target.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    internal static bool SafeDirectory(string rootPath, string targetPath)
    {
        try
        {
            if (!Path.IsPathFullyQualified(rootPath) || !Path.IsPathFullyQualified(targetPath) ||
                rootPath.StartsWith("\\\\", StringComparison.Ordinal) || targetPath.StartsWith("\\\\", StringComparison.Ordinal)) return false;
            var root = Path.GetFullPath(rootPath);
            var target = Path.GetFullPath(targetPath);
            if (!Inside(root, target) || !Directory.Exists(target)) return false;
            for (var directory = new DirectoryInfo(target); directory is not null; directory = directory.Parent)
                if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) return false;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    private static T Cast<T>(object value) => (T)value;
    private static async Task<T> Read<T>(Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or TimeoutException or HttpRequestException)
        { throw new InvalidOperationException("OwlAgents backend request failed; inspect the dedicated backend locally."); }
    }
}
