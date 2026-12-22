using ModelContextProtocol.Server;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>
/// Orden en el que se anuncian las tools. MCP 2026-07-28 pide que <c>tools/list</c> salga ordenado de
/// forma determinista, y el descubrimiento por reflexion no lo garantiza: el SDK guarda las tools en
/// un diccionario, asi que el orden de salida no es ni el de declaracion ni ninguno estable por
/// contrato. Aqui se fija a mano: primero las de ticket, despues las de agente en el orden en que se
/// usan (descubrir, arrancar, conversar, cerrar).
/// </summary>
public static class OwlToolOrder
{
    public static IReadOnlyList<string> Names { get; } =
    [
        "owl_agent_providers",
        "owl_agent_machines",
        "owl_agent_workspaces",
        "owl_agent_models",
        "owl_agent_list",
        "owl_agent_session_configs",
        "owl_agent_prompts",
        "owl_agent_prompt_create",
        "owl_agent_prompt_update",
        "owl_agent_sessions",
        "owl_agent_groups",
        "owl_agent_group_create",
        "owl_agent_group_update",
        "owl_agent_group_context",
        "owl_agent_group_membership",
        "owl_agent_start",
        "owl_agent_pool_start",
        "owl_agent_send",
        "owl_agent_message_send",
        "owl_agent_resume",
        "owl_agent_output",
        "owl_agent_wait",
        "owl_agent_pool_wait_any",
        "owl_agent_wait_register",
        "owl_agent_wait_result",
        "owl_agent_wait_cancel",
        "owl_agent_stop",
        "owl_agent_model",
        "owl_agent_usage",
        "owl_provider_quota",
        "owl_agent_provider_limits",
        "owl_agent_capacity",
        "owl_agent_file_changes",
        "owl_agent_questions",
        "owl_agent_answer",
        "owl_agent_question_cancel",
        "owl_mcp_profiles",
        "owl_mcp_profile_status",
        "owl_mcp_profile_apply",
        "owl_audit_sessions",
        "owl_audit_session",
        "owl_audit_search",
        "owl_audit_stats"
    ];

    private static readonly Dictionary<string, int> Positions =
        Names.Select((name, index) => (name, index))
            .ToDictionary(entry => entry.name, entry => entry.index, StringComparer.Ordinal);

    /// <summary>Posicion de una tool; las que no esten en la lista van al final, por nombre.</summary>
    public static int IndexOf(string name) =>
        Positions.TryGetValue(name, out var index) ? index : int.MaxValue;
}

/// <summary>
/// Coleccion de tools que se enumera en el orden de <see cref="OwlToolOrder"/> en vez de en el del
/// diccionario interno del SDK.
/// </summary>
internal sealed class OrderedToolCollection : McpServerPrimitiveCollection<McpServerTool>
{
    public override IEnumerator<McpServerTool> GetEnumerator() => Ordered().GetEnumerator();

    public override McpServerTool[] ToArray() => [.. Ordered()];

    private List<McpServerTool> Ordered()
    {
        // Se recorre por nombre y no con base.ToArray() para no llamar a un miembro virtual que esta
        // sobrescrito aqui mismo.
        var tools = new List<McpServerTool>();
        foreach (var name in PrimitiveNames)
        {
            if (TryGetPrimitive(name, out var tool))
            {
                tools.Add(tool);
            }
        }

        tools.Sort((left, right) =>
        {
            var order = OwlToolOrder.IndexOf(left.ProtocolTool.Name)
                .CompareTo(OwlToolOrder.IndexOf(right.ProtocolTool.Name));
            return order != 0
                ? order
                : string.CompareOrdinal(left.ProtocolTool.Name, right.ProtocolTool.Name);
        });

        return tools;
    }
}
