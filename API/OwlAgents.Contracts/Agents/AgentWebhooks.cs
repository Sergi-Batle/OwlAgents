using System.Runtime.Serialization;

namespace OwlAgents.Contracts.Agents;

[DataContract]
public sealed class AgentWebhookRs
{
    [DataMember(Order = 1)] public string WebhookId { get; set; } = "";
    [DataMember(Order = 2)] public string Url { get; set; } = "";
    [DataMember(Order = 3)] public List<string> Events { get; set; } = [];
    [DataMember(Order = 4)] public bool Enabled { get; set; }
    [DataMember(Order = 5)] public DateTime CreatedAt { get; set; }
    [DataMember(Order = 6)] public DateTime? LastAttemptAt { get; set; }
    [DataMember(Order = 7)] public int? LastStatus { get; set; }
    [DataMember(Order = 8)] public string? LastError { get; set; }
}

[DataContract]
public sealed class GetAgentWebhooksRs
{
    [DataMember(Order = 1)] public List<AgentWebhookRs> Webhooks { get; set; } = [];
}

[DataContract]
public sealed class CreateAgentWebhookRq
{
    [DataMember(Order = 1)] public string Url { get; set; } = "";
    [DataMember(Order = 2)] public List<string> Events { get; set; } = [];
    [DataMember(Order = 3)] public bool Enabled { get; set; } = true;
}

[DataContract]
public sealed class CreateAgentWebhookRs
{
    [DataMember(Order = 1)] public AgentWebhookRs Webhook { get; set; } = new();
    // Solo se devuelve al alta o al rotar. El listado y el objeto Webhook nunca incluyen secretos.
    [DataMember(Order = 2)] public string Secret { get; set; } = "";
}

[DataContract]
public sealed class UpdateAgentWebhookRq
{
    [DataMember(Order = 1)] public string Url { get; set; } = "";
    [DataMember(Order = 2)] public List<string> Events { get; set; } = [];
    [DataMember(Order = 3)] public bool Enabled { get; set; } = true;
    [DataMember(Order = 4)] public bool RotateSecret { get; set; }
}

[DataContract]
public sealed class UpdateAgentWebhookRs
{
    [DataMember(Order = 1)] public AgentWebhookRs Webhook { get; set; } = new();
    [DataMember(Order = 2)] public string? Secret { get; set; }
}
