using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Infrastructure;
using System.ComponentModel;
using OwlAgents.Core.Audit;

namespace OwlAgents.Mcp.Mcp;

[McpServerToolType]
public sealed partial class OwlTools(OwlAgentService agents, McpProfileService profiles,
    AuditService? audit = null, OwlWaitService? waits = null, AgentMachineRoutes? routes = null)
{
    private const int MaximumWaitSeconds = 7200;
    private const int DefaultWakeWaitSeconds = 7200;
    private const int DefaultInactivitySeconds = 300;
    private const int DefaultSessionLimit = 50;
    private const int MaximumSessionLimit = 200;
    private const string MachineTarget = "Use the machineId from owl_agent_start for a session on a configured peer API. Omit for the default API.";
    private const string MachineCatalog = "Optional machineId from owl_agent_machines. Reads the catalog of its configured API, or the default API when omitted.";

    private OwlAgentService AgentsFor(string? machineId) => routes?.Find(machineId)?.Agents ?? agents;

    private OwlWaitService WaitsFor(string? machineId) => routes?.Find(machineId)?.Waits ?? waits
        ?? throw new InvalidOperationException("OwlWaitService is not registered.");

    [McpServerTool(Name = "owl_agent_providers", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentProvidersResult))]
    [Description("Lists the agent providers available through OwlAgents.Api, including their aliases, capabilities and supported thinking levels. Use it before starting a session when the provider or thinking level is not known.")]
    public Task<CallToolResult> GetAgentProviders(
        [Description(MachineCatalog)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetProvidersAsync(cancellationToken)));

    [McpServerTool(Name = "owl_agent_machines", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentMachinesResult))]
    [Description("Lists registered agent machines and their current presence and runtime availability, including configured peer APIs in stdio. Use machineId from this result to target owl_agent_start at a specific host.")]
    public Task<CallToolResult> GetAgentMachines(CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await (routes?.ListAsync(agents, cancellationToken) ?? agents.GetMachinesAsync(cancellationToken))));

    [McpServerTool(Name = "owl_agent_workspaces", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentWorkspacesResult))]
    [Description("Lists the workspace catalog accepted by OwlAgents.Api. Use workspaceId with owl_agent_start to run in a catalogued root, optionally narrowed by relativePath.")]
    public Task<CallToolResult> GetAgentWorkspaces(
        [Description(MachineCatalog)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetWorkspacesAsync(cancellationToken)));

    [McpServerTool(Name = "owl_agent_models", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentModelsResult))]
    [Description("Lists the models registered for one provider, including the model id accepted by start/model and its thinking options. Use owl_agent_providers first when the provider key is unknown.")]
    public Task<CallToolResult> GetAgentModels(
        [Description("Provider key or alias, for example claude, codex, pi or grok.")] string provider,
        [Description(MachineCatalog)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetModelsAsync(provider, cancellationToken)));

    [McpServerTool(Name = "owl_agent_list", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentListResult))]
    [Description("Lists the agent configurations stored in owl.Agent: a named agent, the owl.LlmType model it runs on and the thinking level it starts with. The name of a row is what owl_agent_start accepts as agent; provider, modelId and thinkingOptions come resolved from the catalog and are informational, not start parameters. defaultThinking is the level the agent starts with when the caller does not pass one, and an empty defaultThinking means high. A configuration whose model is missing from the catalog comes back with an empty provider: it cannot be started until the catalog is fixed. Set includePrompts to false to skip the prompts assigned in owl.AgentPrompt, which cost one extra call per agent.")]
    public Task<CallToolResult> GetAgentList(
        [Description("Include the prompts assigned to each agent in owl.AgentPrompt (name and id, not the prompt text).")] bool includePrompts = true,
        [Description(MachineCatalog)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetAgentListAsync(includePrompts, cancellationToken)));

    [McpServerTool(Name = "owl_agent_session_configs", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentSessionConfigListResult))]
    [Description("Lists the startup presets stored in owl.AgentSessionConfig: a named preset that pairs an owl.Agent configuration with an optional owl.Prompt template and an optional ticket status. The name of a row, or its numeric agentSessionConfigID, is what owl_agent_start and owl_agent_pool_start take as sessionConfig: the preset then supplies the agent, and its prompt template is prepended to the prompt of the call. isDevSession marks the presets whose sessions belong to the the issue tracker side; devOnly lists only those. A preset is a starting point, not a lock: an explicit agent or thinking in the start call still wins.")]
    public Task<CallToolResult> GetAgentSessionConfigs(
        [Description("List only the presets marked as development sessions in owl.AgentSessionConfig.")] bool devOnly = false,
        [Description(MachineCatalog)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetSessionConfigsAsync(devOnly, cancellationToken)));

    [McpServerTool(Name = "owl_agent_prompts", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentPromptListResult))]
    [Description("Lists the prompt library stored in owl.Prompt: the reusable templates a session can start from, and what owl.AgentSessionConfig points at through promptID. A prompt is just a name and a text, with no provider and no type: any prompt can be sent to any agent. The plain listing leaves the text out and reports name, first line, length and modifiedDate, because the whole library with its bodies does not fit in a client token budget; pass promptId to get one row with its full value, or includeValue to get every body at once.")]
    public Task<CallToolResult> GetAgentPrompts(
        [Description("Return only this owl.Prompt row, with its full text.")] int? promptId = null,
        [Description("Include the full text of every prompt. Expensive: the library is long.")] bool includeValue = false,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.GetPromptsAsync(promptId, includeValue, cancellationToken)));

    [McpServerTool(Name = "owl_agent_prompt_create", ReadOnly = false, Destructive = false,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentPromptSaveResult))]
    [Description("Creates a prompt in owl.Prompt from a name and a text, and returns the stored row with its new promptID. The name is what a person reads in the library and is capped at 100 characters; the text is the template itself, so {{TASK}} and any other placeholder are stored verbatim and resolved by whoever starts the session. Nothing else is stored: a prompt carries no provider and no type. The call is not idempotent, so repeating it creates a second row; to change an existing one use owl_agent_prompt_update.")]
    public Task<CallToolResult> CreateAgentPrompt(
        [Description("Name of the prompt in owl.Prompt, at most 100 characters.")] string name,
        [Description("Template text stored in owl.Prompt.Value, verbatim.")] string value,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.CreatePromptAsync(name, value, cancellationToken)));

    [McpServerTool(Name = "owl_agent_prompt_update", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentPromptSaveResult))]
    [Description("Edits an existing owl.Prompt row by promptID: pass name to rename it, value to replace its text, or both. What is omitted keeps the stored content, so renaming does not require resending the body. value replaces the text as a whole; there is no partial edit, so read the current one with owl_agent_prompts first when the new text builds on it. Presets in owl.AgentSessionConfig point at the prompt by id, so an edit reaches every session started from them afterwards.")]
    public Task<CallToolResult> UpdateAgentPrompt(
        [Description("Id of the owl.Prompt row to edit.")] int promptId,
        [Description("New name, at most 100 characters. Omit it to keep the stored one.")] string? name = null,
        [Description("New template text, replacing the stored one. Omit it to keep the stored one.")] string? value = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.UpdatePromptAsync(promptId, name, value, cancellationToken)));

    [McpServerTool(Name = "owl_agent_sessions", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentSessionListResult))]
    [Description("Lists the current user's sessions in SQL-paginated order (newest first). Filter by workspaceId or onlyUnassigned; use nextOffset while hasMore=true. The page is retrieved from SQL rather than loading all history." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> GetAgentSessions(
        [Description("Include sessions already completed, stopped or failed.")] bool includeCompleted = false,
        [Description("Optional machineId to select the configured API and filter sessions.")] string? machineId = null,
        [Description("Page size, 1..200; defaults to 50.")] int limit = DefaultSessionLimit,
        [Description("Zero-based page offset. Use nextOffset from the previous response.")] int offset = 0,
        [Description("Exact workspace ID (from owl_agent_workspaces); omit for all workspaces.")] string? workspaceId = null,
        [Description("Show only historical sessions with null workspaceId. Cannot combine with workspaceId.")] bool onlyUnassigned = false,
        [Description("Include full Prompt and Metadata for each row. Disabled by default for efficient pages.")] bool includeContent = false,
        [Description("Optional exact agentsGroupID to list only sessions belonging to that group.")] int? agentsGroupId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetSessionsAsync(
                includeCompleted, machineId, cancellationToken, SessionLimit(limit),
                workspaceId: workspaceId, offset: offset, onlyUnassigned: onlyUnassigned,
                includeContent: includeContent, agentsGroupId: agentsGroupId)));
    [McpServerTool(Name = "owl_agent_start", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentStartResult))]
    [Description("Starts an agent session from a stored owl.Agent configuration and returns its server-issued internalSessionId handle for every later agent tool. The configuration supplies the provider, the model and the default thinking level, so a session can never be started with a provider/model pair nobody catalogued. Pass either agent or sessionConfig: a sessionConfig (owl.AgentSessionConfig, listed by owl_agent_session_configs) supplies the agent and prepends its prompt template to prompt, and an explicit agent or thinking still wins over it. prompt is required unless the preset carries one. Even with waitSeconds=0 the call waits up to 20 seconds for the runtime to confirm the CLI started and reports running=true; startTimedOut=true only means the start was slow, never that it failed, so keep the handle and wait anyway. Reusing idempotencyKey returns the original session. taskId detects overlapping attempts and onConflict selects reject (default), resume or replace. For asynchronous delegation set waitSeconds=0, then make exactly one owl_agent_wait call: its pending result wakes the caller when the turn rests. A positive waitSeconds can wait inline up to 7200 seconds. Idle and Completed are reusable resting states, not proof that the session is dead." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> StartAgent(
        [Description("Agent configuration to run: the owl.Agent name, or its numeric agentConfigID when two configurations share a name. owl_agent_list is the catalog. Required unless sessionConfig supplies the agent, and it overrides the preset's agent when both are given.")] string? agent = null,
        [Description("Initial prompt sent to the agent. Required unless sessionConfig carries a prompt; with both, the preset's template goes first and this text after it.")] string? prompt = null,
        [Description("Startup preset from owl.AgentSessionConfig: its name, or its numeric agentSessionConfigID. It supplies the agent and, when it has one, the prompt template. owl_agent_session_configs is the catalog.")] string? sessionConfig = null,
        [Description("Optional thinking level. Defaults to the agent's defaultThinking, and to high when the agent declares none. The level is checked against the thinkingOptions of the agent's model and the start fails with the allowed levels; it is never quietly replaced by another level.")] string? thinking = null,
        [Description("Catalogued workspace id. Use this path or repo, never both.")] string? workspaceId = null,
        [Description("Optional path relative to workspaceId.")] string? relativePath = null,
        [Description("Free repository path. Use this path or workspaceId, never both.")] string? repo = null,
        [Description("Optional worktree path associated with repo.")] string? worktree = null,
        [Description("Optional display title for the session.")] string? title = null,
        [Description("Optional target machineId from owl_agent_machines. The configured target API supplies agents, presets and workspaces. Use this same machineId for follow-up calls to a peer session.")] string? machineId = null,
        [Description("Optional key that makes repeated start requests return the same session.")] string? idempotencyKey = null,
        [Description("Optional stable logical task id used to detect overlapping sessions. Cannot be combined with externalRefType/externalRefId.")] string? taskId = null,
        [Description("Conflict policy for taskId: reject (default), resume or replace.")] string? onConflict = null,
        [Description("Optional external reference type associated with the session.")] string? externalRefType = null,
        [Description("Optional external reference id associated with the session.")] string? externalRefId = null,
        [Description("Reusable agents group ID, from owl_agent_group_create.")] int? agentsGroupId = null,
        [Description("Parent session ID; inherit its agents group.")] string? parentInternalSessionId = null,
        [Description("Descriptive agent role: coordinator, coder, reviewer, etc.")] string? role = null,
        [Description("Descriptive capability tags for group discovery.")] string[]? capabilities = null,
        [Description("Seconds to wait for the turn. Zero does not wait; values above 7200 are capped.")] int waitSeconds = 0,
        [Description("Optional output stream; default is the agent response stream, or use all for every stream.")] string? stream = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).StartAsync(
                new AgentStartRequest
                {
                    Agent = agent,
                    SessionConfig = sessionConfig,
                    Prompt = prompt,
                    Destination = new AgentDestination(workspaceId, relativePath, repo, worktree),
                    Thinking = thinking,
                    Title = title,
                    MachineId = machineId,
                    IdempotencyKey = idempotencyKey,
                    TaskId = taskId,
                    OnConflict = onConflict,
                    ExternalRefType = externalRefType,
                    ExternalRefId = externalRefId,
                    AgentsGroupId = agentsGroupId,
                    ParentInternalSessionId = parentInternalSessionId,
                    Role = role, Capabilities = capabilities,
                    Wait = Wait(waitSeconds, stream)
                },
                onDelta: null,
                cancellationToken)));

    [McpServerTool(Name = "owl_agent_pool_start", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentPoolStartResult))]
    [Description("Starts 1-16 independent agent sessions concurrently as a caller-managed pool. Each memberId maps to one session handle and cursor. If poolId is omitted Owl creates one; retry with the returned poolId to reuse derived idempotency keys. The tool returns after every start request has either produced a handle or an item-level error, and every member waits up to 20 seconds in parallel for its CLI to confirm the start, which runningCount reports. It never waits for agent turns: use owl_agent_pool_wait_any for those.")]
    public Task<CallToolResult> StartAgentPool(
        [Description("Pool members to launch concurrently. memberId must be unique; each member supplies agent or sessionConfig, a prompt, and either workspaceId or repo.")] AgentPoolStartItem[] members,
        [Description("Stable pool identity for idempotent retries. Omit only on the first attempt, then retain the returned poolId.")] string? poolId = null,
        [Description("Optional target machineId for members without their own machineId. All members must use the same API.")] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
        {
            var targets = (members ?? []).Select(member => machineId is null || !string.IsNullOrWhiteSpace(member.MachineId)
                ? member : member with { MachineId = machineId }).ToArray();
            var backends = targets.Select(member => AgentsFor(member.MachineId)).Distinct().ToArray();
            if (backends.Length > 1)
                throw new ArgumentException("A pool must use one OwlAgents API. Start a separate pool for each API.");

            return OwlToolResults.Create(await (backends.SingleOrDefault() ?? agents)
                .StartPoolAsync(poolId, targets, cancellationToken));
        });

    [McpServerTool(Name = "owl_agent_send", ReadOnly = false, Destructive = false,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentTurnResult))]
    [Description("Sends one message to an existing agent session. To avoid polling, set waitSeconds=0 and then make exactly one owl_agent_wait call from the returned lastSeq; that pending call wakes the caller when the reply rests. A positive waitSeconds can wait inline up to 7200 seconds. For claude and grok, Idle is the normal end of a turn." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> SendAgentMessage(
        [Description("Server-issued internal session handle returned by owl_agent_start.")] string internalSessionId,
        [Description("Message to send to the agent.")] string message,
        [Description("Optional dispatch kind: auto, turn, steer or followUp.")] string? kind = null,
        [Description("Optional backend idempotency key for this message.")] string? idempotencyKey = null,
        [Description("Seconds to wait for the reply. Zero does not wait; values above 7200 are capped.")] int waitSeconds = 0,
        [Description("Optional output stream; default is the agent response stream, or use all for every stream.")] string? stream = null,
        [Description("Sender session ID; requires senderToken for identity proof.")] string? senderSessionId = null,
        [Description("Per-session credential injected by Owl runtime; never use an arbitrary sender ID alone.")] string? senderToken = null,
        [Description("Reply handle from a received agent message; routes a reply directly.")] string? replyHandle = null,
        [Description("Owner message only: request session context injection into recipient.")] bool includeSessionContext = false,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).SendAsync(
                new AgentSendRequest
                {
                    InternalSessionId = internalSessionId,
                    Message = message,
                    Kind = kind,
                    IdempotencyKey = idempotencyKey,
                    SenderSessionId = senderSessionId,
                    SenderToken = senderToken,
                    ReplyHandle = replyHandle,
                    IncludeSessionContext = includeSessionContext,
                    Wait = Wait(waitSeconds, stream)
                },
                onDelta: null,
                cancellationToken)));

    [McpServerTool(Name = "owl_agent_resume", ReadOnly = false, Destructive = false,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentTurnResult))]
    [Description("Resumes an existing Stopped, Completed or Failed provider session by submitting the next turn. Reuses the same internalSessionId, native provider conversation and full history; never creates a new session. Requires a saved native session ID. Use waitSeconds=0 and then owl_agent_wait with the returned lastSeq." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> ResumeAgent(
        [Description("Existing Owl internal session ID (not a new agent).")] string internalSessionId,
        [Description("Instruction or next message for the resumed conversation.")] string message,
        [Description("Stable key to deduplicate delivery retries.")] string? idempotencyKey = null,
        [Description("Optional seconds to wait for this resumed turn, default 0.")] int waitSeconds = 0,
        [Description("Optional output stream; agent is the default.")] string? stream = null,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).ResumeAsync(
                new AgentSendRequest
                {
                    InternalSessionId = internalSessionId, Message = message,
                    IdempotencyKey = idempotencyKey, Wait = Wait(waitSeconds, stream)
                },
                onDelta: null, cancellationToken)));
    [McpServerTool(Name = "owl_agent_output", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentOutputResult))]
    [Description("Reads incremental agent output after afterSeq. This is the immediate/cursor tool; do not repeatedly poll it to monitor a delegated turn. Use one owl_agent_wait call instead. A positive waitSeconds is capped at 7200, and timedOut is resumable with lastSeq. requireProgress=true ignores an already resting session until new agent output arrives." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> GetAgentOutput(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Return only output with a sequence greater than this cursor.")] long afterSeq = 0,
        [Description("Maximum output rows to return before folding them into messages.")] int maxLines = 500,
        [Description("Optional output stream; default is the agent response stream, or use all for every stream.")] string? stream = null,
        [Description("Seconds to wait for output or turn completion. Zero does not wait; values above 7200 are capped.")] int waitSeconds = 0,
        [Description("Wait for new agent output even if the session was already Idle; false only observes a turn already in progress.")] bool requireProgress = false,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetOutputAsync(
                new AgentOutputRequest
                {
                    InternalSessionId = internalSessionId,
                    AfterSeq = afterSeq,
                    MaxLines = maxLines,
                    Stream = NormalizeStream(stream),
                    RequireProgress = requireProgress,
                    Wait = Wait(waitSeconds, stream)
                },
                onDelta: null,
                cancellationToken)));

    [McpServerTool(Name = "owl_agent_wait", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentOutputResult))]
    [Description("Registers one pending wait for a delegated agent turn instead of polling. Call it once immediately after owl_agent_start or owl_agent_send returned without waiting, using that result's lastSeq. It completes when the turn rests, stops, fails, an active turn stays silent for inactivitySeconds, or the child asks a native question. waitingForInput=true is not Idle and does not end the turn: answer with owl_agent_answer using the native question id, then call owl_agent_wait again with the same afterSeq. Do not answer by owl_agent_send. inactive=true returns control without stopping the session. The 7200-second safety bound is not a polling cadence." + OwlToolResults.TimestampDescription)]
    public Task<CallToolResult> WaitForAgentTurn(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Cursor returned by owl_agent_start/send; only later output is returned.")] long afterSeq = 0,
        [Description("Optional output stream; default is the agent response stream, or use all for every stream.")] string? stream = null,
        [Description("Safety timeout for the pending wait. Defaults to two hours and is capped at two hours.")] int waitSeconds = DefaultWakeWaitSeconds,
        [Description("Ignore an already resting state until the delegated turn produces new agent output. Keep true immediately after start/send; set false only to observe a turn known to be active.")] bool requireProgress = true,
        [Description("Return inactive=true when an active turn has no state change or agent output for this many seconds. Defaults to 300; zero disables inactivity detection. The session is not stopped.")] int inactivitySeconds = DefaultInactivitySeconds,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetOutputAsync(
                new AgentOutputRequest
                {
                    InternalSessionId = internalSessionId,
                    AfterSeq = afterSeq,
                    Stream = NormalizeStream(stream),
                    RequireProgress = requireProgress,
                    Wait = Wait(
                        waitSeconds <= 0 ? DefaultWakeWaitSeconds : waitSeconds,
                        stream,
                        inactivitySeconds)
                },
                onDelta: null,
                cancellationToken)));

    [McpServerTool(Name = "owl_agent_pool_wait_any", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentPoolWaitResult))]
    [Description("Waits on all pending pool members concurrently but returns when the first member finishes, errors, becomes inactive, or asks a native question. If output.waitingForInput is true the turn is still running: answer with owl_agent_answer, then call this tool again with the returned pending list, which still contains that member. Otherwise process ready and pass exactly the returned pending list. A timeout returns ready empty and every original member in pending.")]
    public Task<CallToolResult> WaitForAnyAgentPoolMember(
        [Description("Pool identity returned by owl_agent_pool_start.")] string poolId,
        [Description("Current pending member handles and cursors. On every repeat pass the pending array returned by the previous call unchanged.")] AgentPoolCursor[] pending,
        [Description("Optional output stream; default is the agent response stream, or use all for every stream.")] string? stream = null,
        [Description("Safety timeout for this wait-any call. Defaults to two hours and is capped at two hours.")] int waitSeconds = DefaultWakeWaitSeconds,
        [Description("Return an active but silent member as ready after this many seconds. Defaults to 300; zero disables inactivity detection and never stops the session.")] int inactivitySeconds = DefaultInactivitySeconds,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).WaitAnyPoolAsync(
                poolId,
                pending ?? [],
                Wait(
                    waitSeconds <= 0 ? DefaultWakeWaitSeconds : waitSeconds,
                    stream,
                    inactivitySeconds),
                NormalizeStream(stream),
                cancellationToken)));

    [McpServerTool(Name = "owl_agent_stop", ReadOnly = false, Destructive = true,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentStopResult))]
    [Description("Stops an agent session by interrupting its host process, then reports the resulting session state. Repeating the request is safe once the process has stopped.")]
    public Task<CallToolResult> StopAgent(
        [Description("Server-issued internal session handle to stop.")] string internalSessionId,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).StopAsync(internalSessionId, cancellationToken)));

    [McpServerTool(Name = "owl_agent_model", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentModelChangeResult))]
    [Description("Changes the model and optional thinking level for a live agent session. The change applies to the next turn; repeating the same values leaves the same configuration.")]
    public Task<CallToolResult> UpdateAgentModel(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Model id or model name within the session provider.")] string model,
        [Description("Optional thinking level supported by the selected model.")] string? thinking = null,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).UpdateModelAsync(internalSessionId, model, thinking, cancellationToken)));

    [McpServerTool(Name = "owl_agent_usage", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentUsageResult))]
    [Description("Returns provider-reported token, context and cost usage for a session, with history after afterId. Providers that do not report usage return an empty or partial result rather than invented numbers.")]
    public Task<CallToolResult> GetAgentUsage(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Return usage history entries with an id greater than this cursor.")] long afterId = 0,
        [Description("Maximum number of usage history entries to return.")] int limit = 50,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetUsageAsync(internalSessionId, afterId, limit, cancellationToken)));

    [McpServerTool(Name = "owl_provider_quota", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(ProviderQuotaResult))]
    [Description("Returns the Grok/SuperGrok subscription quota (weekly when reported, monthly for unified billing). This is account-level quota, not per-session token usage. Never estimates missing percentages.")]
    public Task<CallToolResult> GetProviderQuota(
        [Description("Grok subscription provider: grok, grokpi or xai.")] string provider = "grok",
        [Description("Request a new reading; at least 30 seconds between upstream requests.")] bool refresh = false,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await agents.GetProviderQuotaAsync(provider, refresh, cancellationToken)));

    [McpServerTool(Name = "owl_agent_file_changes", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentFileChangesResult))]
    [Description("Returns file mutations observed for an agent session after afterSeq, plus the last sequence cursor for the next poll.")]
    public Task<CallToolResult> GetAgentFileChanges(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Return changes with a sequence greater than this cursor.")] long afterSeq = 0,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetFileChangesAsync(internalSessionId, afterSeq, cancellationToken)));

    [McpServerTool(Name = "owl_agent_questions", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentQuestionsResult))]
    [Description("Lists native interactive questions pending for a session (Pi extension UI, Codex requestUserInput, Claude AskUserQuestion). waitingForInput does not change session status and is not Idle. Answer with owl_agent_answer, then continue the same owl_agent_wait. Do not send the answer as a chat turn.")]
    public Task<CallToolResult> GetAgentQuestions(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("Include already resolved questions still known to this API process. Resolved native callbacks are not replayed after the provider process dies.")] bool includeResolved = false,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).GetQuestionsAsync(internalSessionId, includeResolved, cancellationToken)));

    [McpServerTool(Name = "owl_agent_answer", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentQuestionAnswerResult))]
    [Description("Answers one pending native question so the child continues the same provider call. selected labels must match the question options; text is the free-form answer. Repeating the same payload is idempotent. A different payload conflicts. provider_lost means the native callback died and the answer is not replayed. Secret answers are not echoed.")]
    public Task<CallToolResult> AnswerAgentQuestion(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("questionRequestId from owl_agent_wait or owl_agent_questions.")] string questionRequestId,
        [Description("One entry per question id. Use selected labels and/or text.")] AgentQuestionAnswerInput[]? answers = null,
        [Description("Optional key. The same key with a different payload is rejected.")] string? idempotencyKey = null,
        [Description("Cancel the questionnaire instead of answering. The provider turn is not stopped.")] bool cancel = false,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).AnswerQuestionAsync(
                internalSessionId, questionRequestId, answers, idempotencyKey, cancel, cancellationToken)));

    [McpServerTool(Name = "owl_agent_question_cancel", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = true, UseStructuredContent = true,
        OutputSchemaType = typeof(AgentQuestionAnswerResult))]
    [Description("Cancels one pending native question. The provider receives its native cancel/decline and the Owl turn keeps running. Repeating the cancel is idempotent. provider_lost means the callback is already gone.")]
    public Task<CallToolResult> CancelAgentQuestion(
        [Description("Server-issued internal session handle.")] string internalSessionId,
        [Description("questionRequestId to cancel.")] string questionRequestId,
        [Description("Optional idempotency key.")] string? idempotencyKey = null,
        [Description(MachineTarget)] string? machineId = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(async () =>
            OwlToolResults.Create(await AgentsFor(machineId).CancelQuestionAsync(
                internalSessionId, questionRequestId, idempotencyKey, cancellationToken)));

    [McpServerTool(Name = "owl_mcp_profiles", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpProfileListResult))]
    [Description("Lists the MCP profiles declared in mcp_profiles/profiles.yaml: which servers each profile activates per project and per CLI (claude, codex, grok, pi), plus the server catalog. Read this before owl_mcp_profile_apply when the profile name is not known.")]
    public Task<CallToolResult> GetMcpProfiles(CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(() =>
            Task.FromResult(OwlToolResults.Create(profiles.List())));

    [McpServerTool(Name = "owl_mcp_profile_status", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpProfileStatusResult))]
    [Description("Compares one MCP profile against the project configuration currently on disk and reports, file by file, whether it already matches or would change. Nothing is written. Use it to see which CLI is running with a configuration the profile no longer describes.")]
    public Task<CallToolResult> GetMcpProfileStatus(
        [Description("Profile name from owl_mcp_profiles.")] string profile,
        [Description("Optional clients to inspect: claude, codex, grok or pi. Defaults to every client the profile declares.")] string[]? clients = null,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(() =>
            Task.FromResult(OwlToolResults.Create(profiles.Status(profile, clients))));

    [McpServerTool(Name = "owl_mcp_profile_apply", ReadOnly = false, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true,
        OutputSchemaType = typeof(McpProfileApplyResult))]
    [Description("Applies an MCP profile to its project, writing only project-scoped configuration: .mcp.json for claude and pi, .claude/settings.local.json for the claude selection, and .codex/config.toml or .grok/config.toml for those CLIs. User-level configuration is read, never written. Set dryRun to preview the same plan without touching disk. Each client picks up the new configuration on its next start.")]
    public Task<CallToolResult> ApplyMcpProfile(
        [Description("Profile name from owl_mcp_profiles.")] string profile,
        [Description("Optional clients to write: claude, codex, grok or pi. Defaults to every client the profile declares.")] string[]? clients = null,
        [Description("Report the plan without writing any file.")] bool dryRun = false,
        CancellationToken cancellationToken = default) =>
        McpToolErrors.InvokeAsync(() =>
            Task.FromResult(OwlToolResults.Create(profiles.Apply(profile, clients, dryRun))));

    private static AgentWaitOptions Wait(
        int waitSeconds,
        string? stream,
        int inactivitySeconds = 0) =>
        new(
            waitSeconds > 0
                ? TimeSpan.FromSeconds(Math.Min(waitSeconds, MaximumWaitSeconds))
                : null,
            NormalizeStream(stream),
            inactivitySeconds > 0
                ? TimeSpan.FromSeconds(Math.Min(inactivitySeconds, MaximumWaitSeconds))
                : null);

    private static string NormalizeStream(string? stream) =>
        string.IsNullOrWhiteSpace(stream) ? AgentTranscript.DefaultStream : stream.Trim();

    /// <summary>
    /// Un listado sin tope no cabe en el cliente, asi que el cero no significa "todas": significa el
    /// tope por defecto. El catalogo entero solo lo usa el arranque, dentro del servicio.
    /// </summary>
    private static int SessionLimit(int limit) =>
        limit <= 0 ? DefaultSessionLimit : Math.Min(limit, MaximumSessionLimit);
}
