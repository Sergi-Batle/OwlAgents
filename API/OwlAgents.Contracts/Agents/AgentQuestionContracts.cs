using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

// Preguntas interactivas nativas (Pi extension UI, Codex requestUserInput, Claude AskUserQuestion).
// No es un estado de sesion: Status sigue siendo 0..7. WaitingForInput viaja aparte para que un
// cliente viejo no confunda la pausa con Idle ni con el fin del turno.

[DataContract]
public sealed class AgentQuestionOptionData
{
    [DataMember(Order = 1)] public string Label { get; set; } = "";
    [DataMember(Order = 2)] public string? Description { get; set; }
    [DataMember(Order = 3)] public string? Preview { get; set; }
}

[DataContract]
public sealed class AgentQuestionItemData
{
    [DataMember(Order = 1)] public string QuestionId { get; set; } = "";
    [DataMember(Order = 2)] public string Question { get; set; } = "";
    [DataMember(Order = 3)] public string? Header { get; set; }
    [DataMember(Order = 4)] public bool MultiSelect { get; set; }
    [DataMember(Order = 5)] public bool AllowFreeform { get; set; }
    [DataMember(Order = 6)] public bool Secret { get; set; }
    [DataMember(Order = 7)] public bool AllowEmpty { get; set; }
    [DataMember(Order = 8)] public string? Placeholder { get; set; }
    [DataMember(Order = 9)] public List<AgentQuestionOptionData> Options { get; set; } = [];
}

[DataContract]
public sealed class AgentQuestionData
{
    [DataMember(Order = 1)] public string QuestionRequestId { get; set; } = "";
    [DataMember(Order = 2)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 3)] public string Provider { get; set; } = "";
    [DataMember(Order = 4)] public string CorrelationId { get; set; } = "";
    [DataMember(Order = 5)] public string? Method { get; set; }
    [DataMember(Order = 6)] public string? ThreadId { get; set; }
    [DataMember(Order = 7)] public string? TurnId { get; set; }
    [DataMember(Order = 8)] public string? ItemId { get; set; }
    [DataMember(Order = 9)] public string? ToolUseId { get; set; }
    [DataMember(Order = 10)] public string State { get; set; } = AgentQuestionStates.Pending;
    [DataMember(Order = 11)] public bool Replayable { get; set; } = true;
    [DataMember(Order = 12)] public bool HasSecret { get; set; }
    [DataMember(Order = 13)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 14)] public DateTime? ResolvedAt { get; set; }
    [DataMember(Order = 15)] public string? Resolution { get; set; }
    [DataMember(Order = 16)] public int? TimeoutMs { get; set; }
    [DataMember(Order = 17)] public List<AgentQuestionItemData> Questions { get; set; } = [];
}

public static class AgentQuestionStates
{
    public const string Pending = "pending";
    public const string Answered = "answered";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";
    public const string ProviderLost = "provider_lost";
}

[DataContract]
public sealed class AgentQuestionAnswerData
{
    [DataMember(Order = 1)] public string QuestionId { get; set; } = "";
    [DataMember(Order = 2)] public List<string> Selected { get; set; } = [];
    [DataMember(Order = 3)] public string? Text { get; set; }
}

[DataContract]
public sealed class ListAgentQuestionsRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public bool IncludeResolved { get; set; }
}

[DataContract]
public sealed class ListAgentQuestionsRs
{
    [DataMember(Order = 1)] public List<AgentQuestionData> Questions { get; set; } = [];
}

[DataContract]
public sealed class AnswerAgentQuestionRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string QuestionRequestId { get; set; } = "";
    [DataMember(Order = 3)] public string? IdempotencyKey { get; set; }
    [DataMember(Order = 4)] public bool Cancel { get; set; }
    [DataMember(Order = 5)] public List<AgentQuestionAnswerData> Answers { get; set; } = [];
}

[DataContract]
public sealed class AnswerAgentQuestionRs
{
    [DataMember(Order = 1)] public AgentQuestionData? Question { get; set; }
    [DataMember(Order = 2)] public bool Applied { get; set; }
    [DataMember(Order = 3)] public bool Replayable { get; set; }
    [DataMember(Order = 4)] public string? Code { get; set; }
    [DataMember(Order = 5)] public string? Note { get; set; }
}

[DataContract]
public sealed class CancelAgentQuestionRq
{
    [DataMember(Order = 1)] public string InternalSessionId { get; set; } = "";
    [DataMember(Order = 2)] public string QuestionRequestId { get; set; } = "";
    [DataMember(Order = 3)] public string? IdempotencyKey { get; set; }
}
