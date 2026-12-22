using System.Reflection;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Codex;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Codex;

namespace OwlAgents.Tests.Fakes;

public class NativeCodexManager : DispatchProxy, IAgentNativeSessionBrowser
{
    public readonly List<string> Calls = [];
    public IReadOnlyList<string> ThreadIds = ["own", "foreign", "unregistered"];
    public static ICodexAppServerSessionManager Create() => Create<ICodexAppServerSessionManager, NativeCodexManager>();
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method!.Name == "get_Key") return "codex";
        if (method.Name == "get_Aliases") return Array.Empty<string>();
        if (method.Name == "get_Capabilities") return FakeAgentProvider.DefaultCapabilities() with { SupportsSessionListing = true };
        Calls.Add(method.Name);
        return method.Name switch
        {
            "ListRecentSessionsAsync" => Task.FromResult<IReadOnlyList<CodexSessionData>>(ThreadIds.Select(id => new CodexSessionData { ThreadId = id }).ToList()),
            "GetSessionDetailAsync" => Task.FromResult(new CodexSessionDetailData()),
            "GetSessionChangesAsync" => Task.FromResult(new GetCodexSessionChangesRs()),
            "GetSessionFileChangesAsync" => Task.FromResult(new GetSessionFileChangesRs()),
            "LoadSessionAsync" or "SendThreadMessageAsync" or "StopThreadAsync" => Task.CompletedTask,
            _ => throw new NotSupportedException(method.Name)
        };
    }
    public Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit, CancellationToken ct = default)
    {
        Calls.Add("native-list");
        return Task.FromResult<IReadOnlyList<NativeAgentSessionData>>(ThreadIds.Select(id => new NativeAgentSessionData
        { ExternalSessionId = id, Provider = "codex", Cwd = "/offline" }).ToList());
    }
    public Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default)
    { Calls.Add("native-adopt"); return Task.CompletedTask; }
    public Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(string externalSessionId, CancellationToken ct = default)
    { Calls.Add("native-read"); return Task.FromResult<IReadOnlyList<NativeSessionTranscriptItem>>([]); }
}
