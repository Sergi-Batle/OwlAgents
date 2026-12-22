using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace OwlAgents.Mcp.Cloud;

internal sealed class CloudToolPolicy(CloudOptions options)
{
    private static readonly string[] StartArguments = ["agent", "prompt", "thinking", "workspaceId", "relativePath", "title", "idempotencyKey", "taskId", "onConflict"];
    internal static IReadOnlyDictionary<string, string[]> Arguments { get; } = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["owl_agent_providers"] = [], ["owl_agent_models"] = ["provider"], ["owl_agent_workspaces"] = [],
        ["owl_agent_list"] = ["includePrompts"], ["owl_agent_sessions"] = ["includeCompleted", "machineId", "limit", "offset", "workspaceId", "onlyUnassigned", "includeContent"],
        ["owl_agent_start"] = [.. StartArguments, "waitSeconds", "stream"],
        ["owl_agent_pool_start"] = ["members", "poolId"],
        ["owl_agent_send"] = ["internalSessionId", "message", "kind", "idempotencyKey", "waitSeconds", "stream"],
        ["owl_agent_resume"] = ["internalSessionId", "message", "idempotencyKey", "waitSeconds", "stream"],
        ["owl_agent_output"] = ["internalSessionId", "afterSeq", "maxLines", "stream", "waitSeconds", "requireProgress"],
        ["owl_agent_wait"] = ["internalSessionId", "afterSeq", "stream", "waitSeconds", "requireProgress", "inactivitySeconds"],
        ["owl_agent_wait_register"] = ["members", "idempotencyKey", "poolId", "inactivitySeconds", "deadlineSeconds", "clientKind"],
        ["owl_agent_wait_result"] = ["waitId", "afterEventId", "maxEvents", "waitSeconds"],
        ["owl_agent_wait_cancel"] = ["waitId"],
        ["owl_agent_pool_wait_any"] = ["poolId", "pending", "stream", "waitSeconds", "inactivitySeconds"],
        ["owl_agent_stop"] = ["internalSessionId"], ["owl_agent_usage"] = ["internalSessionId", "afterId", "limit"],
        ["owl_provider_quota"] = ["provider", "refresh"],
        ["owl_agent_file_changes"] = ["internalSessionId", "afterSeq"],
        ["owl_agent_questions"] = ["internalSessionId", "includeResolved"],
        ["owl_agent_answer"] = ["internalSessionId", "questionRequestId", "answers", "idempotencyKey", "cancel"],
        ["owl_agent_question_cancel"] = ["internalSessionId", "questionRequestId", "idempotencyKey"]
    };

    public async ValueTask<CallToolResult> Invoke(RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next, CancellationToken cancellationToken)
    {
        if (context.User?.Identity?.IsAuthenticated != true) return AuthenticationRequired(options);
        if (options.FullAccess)
        {
            // Full access means all tools and sessions, not unlimited HTTP request duration.
            // Use the same remote wait budget while leaving local stdio waits unchanged.
            var fullAccessRequest = context.Params!;
            if (fullAccessRequest.Name is "owl_agent_wait" or "owl_agent_pool_wait_any"
                or "owl_agent_start" or "owl_agent_send" or "owl_agent_resume" or "owl_agent_output"
                or "owl_agent_wait_result")
            {
                var args = fullAccessRequest.Arguments is null
                    ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(fullAccessRequest.Arguments, StringComparer.Ordinal);
                var isWait = fullAccessRequest.Name is "owl_agent_wait" or "owl_agent_pool_wait_any";
                var isDurableResult = fullAccessRequest.Name == "owl_agent_wait_result";
                if (isWait && !args.ContainsKey("inactivitySeconds"))
                    args["inactivitySeconds"] = JsonSerializer.SerializeToElement(options.WaitSeconds);
                if (isWait || args.ContainsKey("waitSeconds"))
                {
                    var seconds = args.TryGetValue("waitSeconds", out var supplied)
                        ? supplied.GetInt32() : isDurableResult ? Math.Min(15, options.WaitSeconds) : options.WaitSeconds;
                    args["waitSeconds"] = JsonSerializer.SerializeToElement(
                        isWait && seconds <= 0
                            ? options.WaitSeconds
                            : Math.Clamp(seconds, 0, options.WaitSeconds));
                    fullAccessRequest.Arguments = args;
                }
            }
            return await next(context, cancellationToken);
        }
        var request = context.Params!;
        if (!Arguments.TryGetValue(request.Name, out var allowed)) return Error("Tool is not available remotely.");
        try
        {
            var args = request.Arguments is null ? new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                : new Dictionary<string, JsonElement>(request.Arguments, StringComparer.Ordinal);
            ValidateKeys(args.Keys, allowed);
            if (args.TryGetValue("stream", out var stream) && stream.ValueKind != JsonValueKind.Null &&
                stream.GetString() is { Length: > 0 } value && value != "agent")
                throw new CloudAccessException("Only the agent response stream is available remotely.");
            if (request.Name == "owl_agent_list")
            {
                if (args.TryGetValue("includePrompts", out var include) && include.GetBoolean())
                    throw new CloudAccessException("Prompt libraries are not available remotely.");
                args["includePrompts"] = JsonSerializer.SerializeToElement(false);
            }
            if (request.Name == "owl_agent_start") ValidateStart(JsonSerializer.SerializeToElement(args));
            if (request.Name == "owl_agent_pool_start")
            {
                if (!args.TryGetValue("members", out var members) || members.ValueKind != JsonValueKind.Array || members.GetArrayLength() is < 1 or > 16)
                    throw new CloudAccessException("A pool needs 1..16 members.");
                // Validate the whole batch before any member can launch.
                foreach (var member in members.EnumerateArray())
                {
                    ValidateObject(member, ["memberId", .. StartArguments]);
                    ValidateStart(member);
                }
            }
            if (request.Name == "owl_agent_wait_register")
            {
                if (!args.TryGetValue("members", out var members) || members.ValueKind != JsonValueKind.Array || members.GetArrayLength() is < 1 or > 16)
                    throw new CloudAccessException("A durable wait needs 1..16 members.");
                foreach (var member in members.EnumerateArray())
                    ValidateObject(member, ["internalSessionId", "memberId", "afterSeq", "turnRef"]);
            }
            if (request.Name == "owl_agent_pool_wait_any")
            {
                if (!args.TryGetValue("pending", out var pending) || pending.ValueKind != JsonValueKind.Array || pending.GetArrayLength() is < 1 or > 16)
                    throw new CloudAccessException("A cloud pool wait needs 1..16 pending members.");
                foreach (var member in pending.EnumerateArray()) ValidateObject(member, ["memberId", "internalSessionId", "afterSeq"]);
            }
            var isWait = request.Name is "owl_agent_wait" or "owl_agent_pool_wait_any";
            var isDurableResult = request.Name == "owl_agent_wait_result";
            if (isWait && !args.ContainsKey("inactivitySeconds"))
                args["inactivitySeconds"] = JsonSerializer.SerializeToElement(options.WaitSeconds);
            if (isWait || allowed.Contains("waitSeconds"))
            {
                var seconds = args.TryGetValue("waitSeconds", out var requested) ? requested.GetInt32() : isDurableResult ? Math.Min(15, options.WaitSeconds) : isWait ? options.WaitSeconds : 0;
                if (isWait && seconds <= 0) seconds = options.WaitSeconds;
                args["waitSeconds"] = JsonSerializer.SerializeToElement(Math.Clamp(seconds, 0, options.WaitSeconds));
            }
            if (args.TryGetValue("maxLines", out var lines)) args["maxLines"] = JsonSerializer.SerializeToElement(Math.Clamp(lines.GetInt32(), 1, 500));
            if (args.TryGetValue("limit", out var limit)) args["limit"] = JsonSerializer.SerializeToElement(Math.Clamp(limit.GetInt32(), 1, 200));
            if (args.TryGetValue("offset", out var offset) && (offset.GetInt32() < 0 || offset.GetInt32() > 1_000_000))
                throw new CloudAccessException("Offset out of allowed range.");
            foreach (var cursor in new[] { "afterSeq", "afterId" })
                if (args.TryGetValue(cursor, out var seq) && seq.GetInt64() < 0) throw new CloudAccessException("Cursors must be nonnegative.");
            request.Arguments = args;
            var result = await next(context, cancellationToken);
            if (result.IsError == true) return Error("Cloud operation rejected or backend request failed. Check the request and the dedicated backend locally.");
            return Sanitize(result, request.Name, args, context.Services!.GetRequiredService<CloudApiClient>());
        }
        catch (CloudAccessException exception) { return Error(exception.Message); }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or JsonException)
        { return Error("Invalid cloud tool arguments or unavailable backend."); }
    }

    private void ValidateStart(JsonElement args)
    {
        options.RequireWorkspace(args.TryGetProperty("workspaceId", out var id) ? id.GetString() : null);
        CloudOptions.ValidateRelativePath(args.TryGetProperty("relativePath", out var path) ? path.GetString() : null);
        if (!args.TryGetProperty("agent", out var agent) || string.IsNullOrWhiteSpace(agent.GetString()) ||
            !args.TryGetProperty("prompt", out var prompt) || string.IsNullOrWhiteSpace(prompt.GetString()))
            throw new CloudAccessException("Cloud start requires agent, prompt and an allowed workspaceId.");
    }

    private static void ValidateObject(JsonElement obj, string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object) throw new CloudAccessException("Expected an object.");
        ValidateKeys(obj.EnumerateObject().Select(p => p.Name), allowed);
    }
    private static void ValidateKeys(IEnumerable<string> keys, string[] allowed)
    {
        if (keys.Any(key => !allowed.Contains(key, StringComparer.Ordinal)))
            throw new CloudAccessException("Argument is not allowed remotely (including raw paths, presets and machine overrides).");
    }

    public void ConfigureTool(McpServerTool tool)
    {
        var descriptor = tool.ProtocolTool;
        if (options.FullAccess)
        {
            // HTTP tool metadata must advertise the real remote budget, not the
            // two-hour stdio default (or the stale legacy 20-second policy).
            var fullAccessSchema = JsonNode.Parse(descriptor.InputSchema.GetRawText())!.AsObject();
            if (fullAccessSchema["properties"]?["waitSeconds"] is JsonObject fullAccessWait)
            {
                fullAccessWait["maximum"] = options.WaitSeconds;
                fullAccessWait["default"] = descriptor.Name == "owl_agent_wait_result" ? Math.Min(15, options.WaitSeconds)
                    : descriptor.Name is "owl_agent_wait" or "owl_agent_pool_wait_any" ? options.WaitSeconds : 0;
                fullAccessWait["description"] =
                    $"Remote wait window: default {options.WaitSeconds}s for wait tools, maximum {options.WaitSeconds}s. " +
                    "On timedOut, continue using lastSeq and resumeRequireProgress.";
                descriptor.InputSchema = JsonSerializer.SerializeToElement(fullAccessSchema);
            }
            if (descriptor.Name is "owl_agent_wait" or "owl_agent_pool_wait_any" &&
                fullAccessSchema["properties"]?["inactivitySeconds"] is JsonObject fullAccessInactivity)
            {
                fullAccessInactivity["default"] = options.WaitSeconds;
                fullAccessInactivity["description"] =
                    $"Maximum silent time before returning inactive=true; defaults to {options.WaitSeconds}s in cloud. " +
                    "Set a smaller value explicitly for early inactivity detection; zero disables it.";
                descriptor.InputSchema = JsonSerializer.SerializeToElement(fullAccessSchema);
            }            if (options.AuthMode == "oauth")
            {
                descriptor.Meta ??= new JsonObject();
                descriptor.Meta["securitySchemes"] = SecuritySchemes();
            }
            return;
        }
        var schema = JsonNode.Parse(descriptor.InputSchema.GetRawText())!.AsObject();
        RestrictSchema(schema, Arguments[descriptor.Name]);
        if (descriptor.Name == "owl_agent_start") RequireStartSchema(schema);
        RestrictMembers(schema);
        if (schema["properties"]?["stream"] is JsonObject stream) stream["enum"] = new JsonArray("agent", null);
        if (schema["properties"]?["includePrompts"] is JsonObject prompts)
        { prompts["const"] = false; prompts["default"] = false; }
        if (schema["properties"]?["waitSeconds"] is JsonObject wait)
        {
            wait["maximum"] = options.WaitSeconds;
            wait["default"] = descriptor.Name == "owl_agent_wait_result" ? Math.Min(15, options.WaitSeconds)
                : descriptor.Name is "owl_agent_wait" or "owl_agent_pool_wait_any" ? options.WaitSeconds : 0;
            wait["description"] = $"HTTP wait budget in seconds, capped at {options.WaitSeconds}. Resume timed-out waits using their returned cursor.";
        }
        if (descriptor.Name is "owl_agent_wait" or "owl_agent_pool_wait_any" &&
            schema["properties"]?["inactivitySeconds"] is JsonObject inactivity)
        {
            inactivity["default"] = options.WaitSeconds;
        }        descriptor.InputSchema = JsonSerializer.SerializeToElement(schema);
        descriptor.Description = descriptor.Name switch
        {
            "owl_agent_start" => "Starts one allowed agent with agent, prompt and an allowed workspaceId. No raw paths, presets or machine overrides. Set waitSeconds=0, retain session.internalSessionId and lastSeq, then call owl_agent_wait. startTimedOut means startup is still pending; do not relaunch. Reuse idempotencyKey to prevent duplicate starts.",
            "owl_agent_send" => "Sends a turn to an authorized session. Set waitSeconds=0, then wait from the returned lastSeq. The session remains reusable at Idle or Completed.",
            "owl_agent_wait" => $"Waits at most {options.WaitSeconds}s for a delegated turn or a native question. waitingForInput is not Idle: answer with owl_agent_answer and wait again. requireProgress=true ignores previous Idle/Completed and user-only output; Failed/Stopped return immediately. timedOut is resumable. This cannot independently wake a cloud client. inactivitySeconds never stops the session.",
            "owl_agent_pool_wait_any" => $"Waits concurrently for the first ready, inactive, or questioning pool member for at most {options.WaitSeconds}s. If waitingForInput, answer and pass the returned pending array, which still includes that member. A timeout returns ready empty and all original cursors in pending.",
            "owl_agent_questions" => "Lists native questions for an allowed session. Answer them with owl_agent_answer; do not send a chat turn.",
            "owl_agent_answer" => "Delivers a native answer for an allowed session. Same payload is idempotent. provider_lost is not replayed.",
            "owl_agent_question_cancel" => "Cancels a native question for an allowed session without stopping the turn.",
            "owl_agent_pool_start" => "Starts 1..16 allowed agents concurrently, each with memberId, agent, prompt and an allowed workspaceId. No raw paths, presets or machine overrides. Keep poolId for idempotent retries and pass member cursors to owl_agent_pool_wait_any.",
            "owl_agent_list" => "Lists only allowed agent configurations. includePrompts must be false; no prompt library is exposed.",
            "owl_agent_sessions" => "Lists the dedicated backend owner's sessions within allowed workspaces and agent models. Prompts, native handles and local paths are redacted. Results are bounded by limit (maximum 200).",
            _ => descriptor.Description + $" Cloud access is restricted to the configured caller, workspaces and agent models; waits are capped at {options.WaitSeconds}s and only stream=agent is available."
        };
        if (options.AuthMode == "oauth")
        {
            descriptor.Meta ??= new JsonObject();
            descriptor.Meta["securitySchemes"] = SecuritySchemes();
        }
        if (descriptor.Name is "owl_agent_wait" or "owl_agent_output" && descriptor.OutputSchema is { } output)
        {
            var outputSchema = JsonNode.Parse(output.GetRawText())!;
            outputSchema["properties"]!["resumeRequireProgress"] = new JsonObject { ["type"] = "boolean" };
            descriptor.OutputSchema = JsonSerializer.SerializeToElement(outputSchema);
        }
    }

    // SDK 2.1.0 Tool is sealed and has no extension-data property. Its supported outgoing
    // message filter adds OpenAI's top-level extension after SDK serialization, plus the _meta mirror.
    public Task AddWireMetadata(MessageContext context, McpMessageHandler next, CancellationToken cancellationToken)
    {
        if (options.AuthMode == "oauth" && context.JsonRpcMessage is JsonRpcResponse { Result: JsonObject result } && result["tools"] is JsonArray tools)
            foreach (var tool in tools.OfType<JsonObject>()) tool["securitySchemes"] = SecuritySchemes();
        return next(context, cancellationToken);
    }
    private JsonArray SecuritySchemes() => new(new JsonObject { ["type"] = "oauth2", ["scopes"] = new JsonArray(options.Scope) });

    private static void RestrictSchema(JsonObject schema, string[] allowed)
    {
        if (schema["properties"] is not JsonObject properties) return;
        foreach (var key in properties.Select(p => p.Key).Where(key => !allowed.Contains(key)).ToArray()) properties.Remove(key);
        schema["additionalProperties"] = false;
    }
    private static void RequireStartSchema(JsonObject schema)
    {
        var required = schema["required"] as JsonArray ?? new JsonArray();
        foreach (var key in new[] { "agent", "prompt", "workspaceId" })
            if (!required.Any(value => value?.GetValue<string>() == key)) required.Add(key);
        schema["required"] = required;
    }
    private static void RestrictMembers(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            if (obj["properties"] is JsonObject props && props.ContainsKey("memberId") && props.ContainsKey("agent"))
            { RestrictSchema(obj, ["memberId", .. StartArguments]); RequireStartSchema(obj); }
            foreach (var child in obj.Select(p => p.Value).OfType<JsonNode>().ToArray()) RestrictMembers(child);
        }
        else if (node is JsonArray array) foreach (var child in array.OfType<JsonNode>()) RestrictMembers(child);
    }

    private static CallToolResult Sanitize(CallToolResult result, string name, Dictionary<string, JsonElement> args, CloudApiClient api)
    {
        if (result.StructuredContent is not { } structured) return Error("Backend returned no structured result.");
        var payload = JsonNode.Parse(structured.GetRawText())!;
        Redact(payload);
        if (name is "owl_agent_wait" or "owl_agent_output")
        {
            var required = args.TryGetValue("requireProgress", out var value) ? value.GetBoolean() : name == "owl_agent_wait";
            payload["resumeRequireProgress"] = required && !api.SawProgress(args["internalSessionId"].GetString()!);
        }
        var timedOut = payload["timedOut"]?.GetValue<bool>() == true;
        return new CallToolResult
        {
            StructuredContent = JsonSerializer.SerializeToElement(payload),
            Content = [new TextContentBlock { Text = name + (timedOut ? ": timedOut=true; resume with the returned cursor and continuation fields." : ": completed; see structuredContent.") + " Timestamps are ISO 8601 UTC (Z)." }]
        };
    }

    private static void Redact(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var property in obj.ToArray())
            {
                if (property.Key is "repo" or "rootPath" or "ownerUserId" or "idempotencyKey" or "prompt") obj[property.Key] = "";
                else if (property.Key is "worktree" or "metadata" or "statusReason" or "externalSessionId" or "detail") obj[property.Key] = null;
                else if (property.Key == "error" && property.Value is not null) obj[property.Key] = "Cloud operation rejected or backend request failed.";
                else if (property.Value is not null) Redact(property.Value);
            }
        }
        else if (node is JsonArray array) foreach (var child in array.OfType<JsonNode>()) Redact(child);
    }

    internal static CallToolResult Error(string message) => new() { IsError = true, Content = [new TextContentBlock { Text = message }] };
    internal static CallToolResult AuthenticationRequired(CloudOptions options)
    {
        var result = Error("Authentication required for OwlAgents cloud tools.");
        if (options.AuthMode == "oauth") result.Meta = new JsonObject
        {
            ["mcp/www_authenticate"] = new JsonArray(options.Challenge + ", error=\"invalid_token\", error_description=\"Sign in to the configured OwlAgents account\"")
        };
        return result;
    }
}
