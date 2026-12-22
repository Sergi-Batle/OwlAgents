using System.Runtime.Serialization;
using System.Text.Json.Serialization;

namespace OwlAgents.BaseTypes.Entities.Agents;

[DataContract]
public sealed class AgentTodoItem
{
    [DataMember(Order = 1)] public string Id { get; set; } = "";
    [DataMember(Order = 2)] public string Subject { get; set; } = "";
    [DataMember(Order = 3)] public string? ActiveForm { get; set; }
    [DataMember(Order = 4)] public string Status { get; set; } = "";
    [DataMember(Order = 5)] public List<string>? BlockedBy { get; set; }
    [DataMember(Order = 6)] public string? Owner { get; set; }
}

[DataContract]
public sealed class AgentTodoSummary
{
    [DataMember(Order = 1)] public long Version { get; set; }
    [DataMember(Order = 2)] public int Total { get; set; }
    [DataMember(Order = 3)] public int Pending { get; set; }
    [DataMember(Order = 4)] public int InProgress { get; set; }
    [DataMember(Order = 5)] public int Completed { get; set; }
    [DataMember(Order = 6)] public string? ActiveText { get; set; }
    [DataMember(Order = 7)] public bool IsPartial { get; set; }
    [DataMember(Order = 8)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? UpdatedAt { get; set; }
}

[DataContract]
public sealed class AgentTodoSnapshot
{
    [DataMember(Order = 1)] public long Version { get; set; }
    [DataMember(Order = 2)] public string Source { get; set; } = "live";
    [DataMember(Order = 3)] public bool IsPartial { get; set; }
    [DataMember(Order = 4)] public DateTime UpdatedAt { get; set; }
    [DataMember(Order = 5)] public List<AgentTodoItem> Items { get; set; } = [];
    [DataMember(Order = 6)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentTodoSummary? Summary { get; set; }
}
