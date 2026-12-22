using System.Text.Json;
using System.Text.Json.Serialization;

namespace OwlAgents.Core.Services.Agents.Todos;

internal static class AgentTodoJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}
