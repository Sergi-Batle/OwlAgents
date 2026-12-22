using OwlAgents.BaseTypes.Entities.Agents;

namespace OwlAgents.Core.Services.Agents.Todos;

// Un extractor por proveedor. Fase 1 solo registra pi. Claude y Codex no se implementan aqui.
public interface IAgentTodoExtractor
{
    string ProviderKey { get; }

    bool Matches(string? toolName);

    // null = no hay snapshot nuevo (tool ajena, sin details, o JSON que no es rpiv-todo).
    AgentTodoSnapshot? Extract(string? argsJson, string? resultJson, bool isError, AgentTodoSnapshot? previous);
}
