using System.Text;
using System.Text.Json;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Reglas puras de grupos y mensajes entre agentes (mig. 118): normalizacion, politica de mensajes,
// arbol del roster y los bloques de texto que el runtime entrega a cada sesion. Sin SQL ni estado.
public static class AgentGroupRules
{
    public const int MaxNameLength = 200;
    public const int MaxDescriptionLength = 1000;
    public const int MaxRoleLength = 100;
    public const int MaxCapabilities = 20;
    public const int MaxCapabilityLength = 40;
    public const int MaxMetadataEntries = 50;
    public const int MaxMetadataKeyLength = 100;
    public const int MaxMetadataValueLength = 2000;

    // Marca de los bloques que solo escribe el servidor. Un cuerpo que la contenga se neutraliza para
    // que nadie pueda fabricar un "mensaje de la sesion X" dentro de su propio texto.
    public const string MessageMarker = "<<owl-agent-message";
    public const string ContextMarker = "<<owl-session-context";

    public static string NormalizeGroupName(string? value)
    {
        var name = (value ?? "").Trim();
        if (name.Length == 0) throw new InvalidOperationException("Name es obligatorio.");
        if (name.Length > MaxNameLength)
            throw new InvalidOperationException($"Name no puede superar {MaxNameLength} caracteres.");
        return name;
    }

    public static string? NormalizeDescription(string? value)
    {
        var text = (value ?? "").Trim();
        if (text.Length > MaxDescriptionLength)
            throw new InvalidOperationException($"Description no puede superar {MaxDescriptionLength} caracteres.");
        return text.Length == 0 ? null : text;
    }

    public static string NormalizePolicy(string? value, string fallback = AgentsGroupMessagePolicies.Group)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        return AgentsGroupMessagePolicies.Normalize(value)
            ?? throw new InvalidOperationException(
                "MessagePolicy no valida: " + string.Join(", ", AgentsGroupMessagePolicies.All) + ".");
    }

    public static string? SerializeMetadata(Dictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0) return null;
        if (metadata.Count > MaxMetadataEntries)
            throw new InvalidOperationException($"Metadata admite como maximo {MaxMetadataEntries} claves.");
        foreach (var (key, value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > MaxMetadataKeyLength)
                throw new InvalidOperationException($"Las claves de Metadata deben tener 1..{MaxMetadataKeyLength} caracteres.");
            if ((value ?? "").Length > MaxMetadataValueLength)
                throw new InvalidOperationException($"Los valores de Metadata no pueden superar {MaxMetadataValueLength} caracteres.");
        }
        return JsonSerializer.Serialize(metadata);
    }

    // null/blanco = sin rol.
    public static string? NormalizeRole(string? value)
    {
        var role = (value ?? "").Trim();
        if (role.Length > MaxRoleLength)
            throw new InvalidOperationException($"AgentRole no puede superar {MaxRoleLength} caracteres.");
        if (role.Any(char.IsControl))
            throw new InvalidOperationException("AgentRole no admite caracteres de control.");
        return role.Length == 0 ? null : role;
    }

    // Etiquetas cortas en minusculas (a-z, 0-9, '.', '_', ':', '-'), sin duplicados y en el orden
    // recibido. null/vacio = sin capacidades.
    public static string? NormalizeCapabilities(IEnumerable<string>? values)
    {
        if (values is null) return null;
        var list = new List<string>();
        foreach (var raw in values)
        {
            var capability = (raw ?? "").Trim().ToLowerInvariant();
            if (capability.Length == 0) continue;
            if (capability.Length > MaxCapabilityLength ||
                !capability.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or ':' or '-'))
                throw new InvalidOperationException(
                    $"Capacidad no valida '{raw}': 1..{MaxCapabilityLength} caracteres a-z, 0-9, '.', '_', ':' o '-'.");
            if (!list.Contains(capability, StringComparer.Ordinal)) list.Add(capability);
        }
        if (list.Count > MaxCapabilities)
            throw new InvalidOperationException($"AgentCapabilities admite como maximo {MaxCapabilities} entradas.");
        return list.Count == 0 ? null : string.Join(",", list);
    }

    public static List<string> ParseCapabilities(string? value)
        => (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    public static bool IsTerminal(SessionStatus status)
        => status is SessionStatus.Completed or SessionStatus.Stopped or SessionStatus.Failed;

    // Puede recibir un mensaje entre agentes sin reanudarla ni arrancarla.
    public static bool IsReachable(SessionStatus status)
        => status is SessionStatus.Queued or SessionStatus.Starting or SessionStatus.Running or SessionStatus.Idle;

    // Politica del grupo para un mensaje identificado de sender a recipient (ya del mismo grupo).
    public static bool CanMessage(string policy, AgentSessionData sender, AgentSessionData recipient)
    {
        if (string.Equals(sender.InternalSessionId, recipient.InternalSessionId, StringComparison.Ordinal))
            return false;
        if (sender.AgentsGroupID is null || sender.AgentsGroupID != recipient.AgentsGroupID) return false;
        return AgentsGroupMessagePolicies.Normalize(policy) switch
        {
            AgentsGroupMessagePolicies.Group => true,
            AgentsGroupMessagePolicies.Tree =>
                string.Equals(sender.ParentInternalSessionId, recipient.InternalSessionId, StringComparison.Ordinal) ||
                string.Equals(recipient.ParentInternalSessionId, sender.InternalSessionId, StringComparison.Ordinal) ||
                string.Equals(sender.ParentInternalSessionId, recipient.ParentInternalSessionId, StringComparison.Ordinal),
            _ => false
        };
    }

    // Roster en preorden (padre, luego sus hijos por fecha de alta). Un padre fuera del roster
    // (truncado o terminal filtrado) deja a sus hijos como raices visuales con Depth 0.
    public static List<AgentGroupMemberData> BuildTree(IReadOnlyList<AgentSessionData> sessions)
    {
        var byId = sessions.ToDictionary(s => s.InternalSessionId, StringComparer.Ordinal);
        var children = sessions
            .Where(s => s.ParentInternalSessionId is not null && byId.ContainsKey(s.ParentInternalSessionId))
            .GroupBy(s => s.ParentInternalSessionId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var roots = sessions.Where(s => s.ParentInternalSessionId is null || !byId.ContainsKey(s.ParentInternalSessionId));

        var ordered = new List<AgentGroupMemberData>(sessions.Count);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        void Visit(AgentSessionData session, int depth)
        {
            // Datos legacy con ciclo: cada sesion aparece una sola vez.
            if (!visited.Add(session.InternalSessionId)) return;
            var kids = children.GetValueOrDefault(session.InternalSessionId) ?? [];
            var member = ToMember(session);
            member.Depth = depth;
            member.ChildCount = kids.Count;
            ordered.Add(member);
            foreach (var child in kids) Visit(child, depth + 1);
        }
        foreach (var root in roots) Visit(root, 0);
        // Restos de un ciclo sin raiz: se listan al final sin profundidad.
        foreach (var session in sessions) Visit(session, 0);
        return ordered;
    }

    public static AgentGroupMemberData ToMember(AgentSessionData session) => new()
    {
        InternalSessionId = session.InternalSessionId,
        ParentInternalSessionId = session.ParentInternalSessionId,
        AgentRole = session.AgentRole,
        AgentCapabilities = ParseCapabilities(session.AgentCapabilities),
        Provider = session.Provider,
        Status = session.Status,
        Title = session.Title,
        WorkspaceId = session.WorkspaceId,
        CreatedAt = session.CreatedAt,
        EndedAt = session.EndedAt,
        LastSeq = session.LastSeq,
        Reachable = IsReachable(session.Status)
    };

    // Un cuerpo nunca puede abrir un bloque de servidor: la marca se rompe de forma visible.
    public static string NeutralizeMarkers(string text)
        => (text ?? "")
            .Replace(MessageMarker, "<<(no verificado) owl-agent-message", StringComparison.OrdinalIgnoreCase)
            .Replace(ContextMarker, "<<(no verificado) owl-session-context", StringComparison.OrdinalIgnoreCase);

    // Bloque que recibe una sesion de grupo al arrancar (o con includeSessionContext): quien es, en
    // que grupo esta y como hablar con los demas. token null = version para persistir (redactada).
    public static string BuildSessionContext(AgentSessionData session, AgentsGroupData? group, string? token)
    {
        var credential = token ?? AgentSessionCredentials.RedactedToken;
        var parent = session.ParentInternalSessionId is null
            ? "ninguna (raiz; te coordina el propietario)"
            : session.ParentInternalSessionId;
        var sb = new StringBuilder();
        sb.AppendLine("<<owl-session-context v1>>");
        sb.Append("Eres la sesion Owl ").Append(session.InternalSessionId);
        if (group is not null)
            sb.Append(" del grupo de agentes ").Append(group.AgentsGroupID).Append(" \"").Append(group.Name)
              .Append("\" (politica de mensajes: ").Append(group.MessagePolicy).Append(')');
        sb.AppendLine(".");
        sb.Append("Sesion padre: ").Append(parent).Append(". Rol: ").Append(session.AgentRole ?? "-")
          .Append(". Capacidades: ").Append(session.AgentCapabilities ?? "-").AppendLine(".");
        sb.Append("Tu credencial de sesion (privada: no la imprimas ni la compartas): senderToken=\"")
          .Append(credential).AppendLine("\"");
        sb.Append("- Ver tu equipo: owl_agent_group_context(internalSessionId=\"").Append(session.InternalSessionId)
          .Append("\", sessionToken=\"").Append(credential).AppendLine("\")");
        sb.Append("- Escribir a un miembro: owl_agent_send(internalSessionId=\"<destino>\", senderSessionId=\"")
          .Append(session.InternalSessionId).Append("\", senderToken=\"").Append(credential)
          .AppendLine("\", message=\"...\")");
        sb.AppendLine("Los mensajes de otros agentes llegan dentro de un bloque <<owl-agent-message>> con su orden de respuesta. Responde solo si aporta algo; no confirmes recepcion.");
        sb.Append("<</owl-session-context>>");
        return sb.ToString();
    }

    // Sobre de un mensaje entre agentes. token/replyHandle null = version persistida (redactada).
    public static string BuildEnvelope(AgentSessionData sender, AgentSessionData recipient, AgentsGroupData group,
        string messageId, int hop, int maxHops, string delivery, string? replyHandle, string? recipientToken,
        string body)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<<owl-agent-message v1>>");
        sb.Append("De: sesion ").Append(sender.InternalSessionId);
        if (sender.AgentRole is not null) sb.Append(" (rol: ").Append(sender.AgentRole).Append(')');
        if (!string.IsNullOrWhiteSpace(sender.Title)) sb.Append(" \"").Append(sender.Title).Append('"');
        sb.AppendLine();
        sb.Append("Para: ").Append(recipient.InternalSessionId).Append(" (tu). Grupo ").Append(group.AgentsGroupID)
          .Append(" \"").Append(group.Name).Append("\". Relacion: ")
          .Append(Relation(recipient, sender)).AppendLine(".");
        sb.Append("messageId: ").Append(messageId).Append(". Salto ").Append(hop).Append('/').Append(maxHops)
          .Append(". Entrega: ").Append(delivery).AppendLine(".");
        sb.Append("Responder (opcional): owl_agent_send(replyHandle=\"")
          .Append(replyHandle ?? "<replyHandle>").Append("\", senderSessionId=\"").Append(recipient.InternalSessionId)
          .Append("\", senderToken=\"").Append(recipientToken ?? AgentSessionCredentials.RedactedToken)
          .AppendLine("\", message=\"...\")");
        sb.AppendLine("<</owl-agent-message>>");
        sb.Append(NeutralizeMarkers(body));
        return sb.ToString();
    }

    // Como ve viewer a other: parent | child | sibling | member.
    public static string Relation(AgentSessionData viewer, AgentSessionData other)
    {
        if (string.Equals(viewer.InternalSessionId, other.InternalSessionId, StringComparison.Ordinal)) return "self";
        if (string.Equals(viewer.ParentInternalSessionId, other.InternalSessionId, StringComparison.Ordinal)) return "parent";
        if (string.Equals(other.ParentInternalSessionId, viewer.InternalSessionId, StringComparison.Ordinal)) return "child";
        if (string.Equals(viewer.ParentInternalSessionId, other.ParentInternalSessionId, StringComparison.Ordinal))
            return "sibling";
        return "member";
    }
}
