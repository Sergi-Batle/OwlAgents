using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Codex;

[DataContract]
public sealed class CodexSessionData
{
    [DataMember(Order = 1)] public string ThreadId { get; set; } = "";
    [DataMember(Order = 2)] public string? Name { get; set; }
    [DataMember(Order = 3)] public string Preview { get; set; } = "";
    [DataMember(Order = 4)] public string Cwd { get; set; } = "";
    [DataMember(Order = 5)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 6)] public DateTime UpdatedAt { get; set; }
    [DataMember(Order = 7)] public string Status { get; set; } = "notLoaded";
}

[DataContract]
public sealed class GetRecentCodexSessionsRs
{
    [DataMember(Order = 1)] public List<CodexSessionData> Sessions { get; set; } = [];
}

[DataContract]
public sealed class CodexChatMessageData
{
    [DataMember(Order = 1)] public string Id { get; set; } = "";
    // Roles: user | agent | command (commandExecution) | tool (mcpToolCall) | search (webSearch)
    // | files (fileChange). Los roles de herramienta llevan el titulo en Text y el resultado en Detail.
    [DataMember(Order = 2)] public string Role { get; set; } = "agent";
    [DataMember(Order = 3)] public string Text { get; set; } = "";
    [DataMember(Order = 4)] public string? Detail { get; set; }
}

[DataContract]
public sealed class CodexSessionDetailData
{
    [DataMember(Order = 1)] public string ThreadId { get; set; } = "";
    [DataMember(Order = 2)] public string? Name { get; set; }
    [DataMember(Order = 3)] public string Preview { get; set; } = "";
    [DataMember(Order = 4)] public string Cwd { get; set; } = "";
    [DataMember(Order = 5)] public string Status { get; set; } = "notLoaded";
    [DataMember(Order = 6)] public List<CodexChatMessageData> Messages { get; set; } = [];
}

[DataContract]
public sealed class SendCodexMessageRq
{
    [DataMember(Order = 1)] public string Message { get; set; } = "";
}
