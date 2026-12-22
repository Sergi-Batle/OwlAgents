using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Business.Agents;

// Grupos de agentes y jerarquia entre sesiones (mig. 118).
//
// Un grupo es del propietario de la llamada (IAgentCallerContext) y se reutiliza: el coordinador
// externo (ChatGPT, OwlDesktop) crea o reutiliza uno por nombre y arranca sesiones raiz en el; una
// sesion que delega arranca hijos con ParentInternalSessionId y estos heredan su grupo. Pertenencia,
// rol y capacidades no autorizan nada por si mismos: los mensajes identificados entre agentes los
// autoriza AgentSessionBusiness.SendAgentMessageAsync con la credencial de sesion.
public sealed class AgentsGroupBusiness
{
    private const int DefaultListLimit = 50;
    private const int DefaultRoster = 200;

    private readonly IAgentDbConnectionFactory _factory;
    private readonly AgentsGroupDatabase _groups;
    private readonly AgentSessionDatabase _sessions;
    private readonly IAgentCallerContext _caller;
    private readonly AgentRuntimeOptions _options;
    private readonly AgentSessionCredentials? _credentials;

    public AgentsGroupBusiness(IAgentDbConnectionFactory factory, AgentsGroupDatabase groups,
        AgentSessionDatabase sessions, IAgentCallerContext caller, IOptions<AgentRuntimeOptions> options,
        AgentSessionCredentials? credentials = null)
    {
        _factory = factory;
        _groups = groups;
        _sessions = sessions;
        _caller = caller;
        _options = options.Value;
        _credentials = credentials;
    }

    private string Owner => _caller.OwnerUserId;

    // ============================ CRUD de grupos ============================

    public async Task<AgentsGroupRs> CreateAsync(CreateAgentsGroupRq rq, CancellationToken ct = default)
    {
        var name = AgentGroupRules.NormalizeGroupName(rq.Name);
        var description = AgentGroupRules.NormalizeDescription(rq.Description);
        var policy = AgentGroupRules.NormalizePolicy(rq.MessagePolicy);
        var metadata = AgentGroupRules.SerializeMetadata(rq.Metadata);

        await using var conn = await OpenWithGroupsAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            // Reutilizar por nombre: un coordinador que reintenta no duplica el equipo.
            var existing = await _groups.GetByNameAsync(conn, tx, Owner, name, ct);
            if (existing is not null)
            {
                await tx.CommitAsync(ct);
                return new AgentsGroupRs { Group = existing, Created = false };
            }
            var id = await _groups.InsertAsync(conn, tx, Owner, name, description, policy, metadata, ct);
            var created = await _groups.GetAsync(conn, tx, Owner, id, ct)
                ?? throw new InvalidOperationException("El grupo no existe tras crearlo.");
            await tx.CommitAsync(ct);
            return new AgentsGroupRs { Group = created, Created = true };
        }
        catch (DbException ex) when (AgentDbErrors.IsDuplicate(ex))
        {
            // Carrera con otro alta del mismo nombre: gana la primera y esta la reutiliza.
            await tx.RollbackAsync(ct);
            var winner = await _groups.GetByNameAsync(conn, null, Owner, name, ct)
                ?? throw new AgentException(AgentErrorCodes.GroupConflict, "El nombre de grupo ya existe.", inner: ex);
            return new AgentsGroupRs { Group = winner, Created = false };
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<AgentsGroupRs> UpdateAsync(UpdateAgentsGroupRq rq, CancellationToken ct = default)
    {
        var name = rq.Name is null ? null : AgentGroupRules.NormalizeGroupName(rq.Name);
        var description = rq.Description is null ? null : AgentGroupRules.NormalizeDescription(rq.Description);
        var policy = rq.MessagePolicy is null ? null : AgentGroupRules.NormalizePolicy(rq.MessagePolicy);
        var metadata = rq.Metadata is null ? null : AgentGroupRules.SerializeMetadata(rq.Metadata);
        var clearMetadata = rq.ClearMetadata || rq.Metadata is { Count: 0 };
        var clearDescription = rq.ClearDescription || (rq.Description is not null && description is null);

        await using var conn = await OpenWithGroupsAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            if (!await _groups.UpdateAsync(conn, tx, Owner, rq.AgentsGroupID, name, description, clearDescription,
                    policy, metadata, clearMetadata, ct))
                throw GroupNotFound();
            var updated = await _groups.GetAsync(conn, tx, Owner, rq.AgentsGroupID, ct) ?? throw GroupNotFound();
            await tx.CommitAsync(ct);
            return new AgentsGroupRs { Group = updated, Created = false };
        }
        catch (DbException ex) when (AgentDbErrors.IsDuplicate(ex))
        {
            await tx.RollbackAsync(ct);
            throw new AgentException(AgentErrorCodes.GroupConflict, "Ya existe otro grupo con ese nombre.", inner: ex);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    public async Task<GetAgentsGroupsRs> ListAsync(GetAgentsGroupsRq rq, CancellationToken ct = default)
    {
        var limit = rq.Limit ?? DefaultListLimit;
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(rq.Limit));
        if (rq.Offset is < 0 or > 1_000_000) throw new ArgumentOutOfRangeException(nameof(rq.Offset));
        await using var conn = await OpenWithGroupsAsync(ct);
        var (groups, total) = await _groups.ListAsync(conn, Owner, rq.NameContains, rq.Offset, limit, ct);
        return new GetAgentsGroupsRs { Groups = groups, Total = total };
    }

    public async Task<AgentsGroupRs> GetAsync(int agentsGroupId, CancellationToken ct = default)
    {
        await using var conn = await OpenWithGroupsAsync(ct);
        return new AgentsGroupRs
        {
            Group = await _groups.GetAsync(conn, null, Owner, agentsGroupId, ct) ?? throw GroupNotFound()
        };
    }

    public async Task DeleteAsync(DeleteAgentsGroupRq rq, CancellationToken ct = default)
    {
        await using var conn = await OpenWithGroupsAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            var group = await _groups.GetAsync(conn, tx, Owner, rq.AgentsGroupID, ct) ?? throw GroupNotFound();
            if (!await _groups.DeleteIfEmptyAsync(conn, tx, Owner, group.AgentsGroupID, ct))
                throw new AgentException(AgentErrorCodes.GroupConflict,
                    "El grupo tiene sesiones: no se borra para conservar el historico. Renombralo o reutilizalo.");
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }

    // ============================ pertenencia ============================

    // Adoptar una sesion existente (legacy o no) en un grupo, colgarla de un padre o cambiar su rol.
    // Todo bajo el applock del propietario: dos re-parentings cruzados no pueden cerrar un ciclo.
    public async Task<UpdateSessionMembershipRs> UpdateMembershipAsync(UpdateSessionMembershipRq rq,
        CancellationToken ct = default)
    {
        var internalId = (rq.InternalSessionId ?? "").Trim();
        if (internalId.Length == 0) throw new InvalidOperationException("InternalSessionId es obligatorio.");
        if (rq.LeaveGroup && rq.AgentsGroupID is not null)
            throw new InvalidOperationException("LeaveGroup y AgentsGroupID no se combinan.");

        await using var conn = await OpenWithGroupsAsync(ct);
        await using var tx = (DbTransaction)await conn.BeginTransactionAsync(ct);
        try
        {
            await _sessions.LockOwnerTreeAsync(conn, tx, Owner, ct);
            var session = OwnedOrNotFound(await _sessions.GetForUpdateAsync(conn, tx, internalId, ct));

            var role = rq.AgentRole is null ? session.AgentRole : AgentGroupRules.NormalizeRole(rq.AgentRole);
            var capabilities = rq.AgentCapabilities is null
                ? session.AgentCapabilities
                : AgentGroupRules.NormalizeCapabilities(rq.AgentCapabilities);

            var groupId = rq.LeaveGroup ? null : rq.AgentsGroupID ?? session.AgentsGroupID;
            var parentId = rq.ParentInternalSessionId is null
                ? session.ParentInternalSessionId
                : rq.ParentInternalSessionId.Trim() is { Length: > 0 } requested ? requested : null;

            if (groupId is not null && groupId != session.AgentsGroupID &&
                await _groups.GetAsync(conn, tx, Owner, groupId.Value, ct) is null)
                throw GroupNotFound();

            // Un subarbol no se parte: los hijos siguen al grupo de su padre.
            if (groupId != session.AgentsGroupID &&
                await _sessions.CountChildrenAsync(conn, tx, Owner, internalId, ct) > 0)
                throw new AgentException(AgentErrorCodes.GroupConflict,
                    "La sesion tiene hijos: muevelos o desvinculalos antes de cambiarla de grupo.");

            if (parentId is not null)
            {
                if (string.Equals(parentId, internalId, StringComparison.Ordinal))
                    throw new AgentException(AgentErrorCodes.GroupConflict, "Una sesion no puede ser su propio padre.");
                var parent = OwnedOrNotFound(await _sessions.GetForUpdateAsync(conn, tx, parentId, ct),
                    "La sesion padre no existe.");
                if (groupId is null)
                    throw new AgentException(AgentErrorCodes.GroupConflict,
                        "Una sesion con padre debe pertenecer al grupo del padre.");
                if (parent.AgentsGroupID != groupId)
                    throw new AgentException(AgentErrorCodes.GroupConflict,
                        "El padre pertenece a otro grupo: padre e hijo comparten grupo.");
                await EnsureNoCycleAsync(conn, tx, internalId, parentId, ct);
            }

            await _sessions.UpdateMembershipAsync(conn, tx, Owner, internalId, groupId, parentId, role,
                capabilities, ct);
            if (groupId is not null) await _groups.TouchAsync(conn, tx, Owner, groupId.Value, ct);
            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }

        var updated = await _sessions.GetByInternalIdAsync(conn, internalId, ct)
            ?? throw new AgentException(AgentErrorCodes.SessionNotFound, "La sesion no existe.");
        return new UpdateSessionMembershipRs { Session = updated };
    }

    // Colgar internalId de parentId cierra un ciclo si internalId ya es ancestro de parentId. Tambien
    // acota la profundidad del arbol resultante (la de los descendientes de internalId no se mide:
    // re-parentar un subarbol entero es una operacion del propietario, no de una delegacion en bucle).
    private async Task EnsureNoCycleAsync(DbConnection conn, DbTransaction tx, string internalId,
        string parentId, CancellationToken ct)
    {
        var maxDepth = Math.Max(1, _options.AgentsGroupMaxDepth);
        var chain = await _sessions.GetAncestorChainAsync(conn, tx, Owner, parentId, maxDepth + 1, ct);
        if (chain.Contains(internalId, StringComparer.Ordinal))
            throw new AgentException(AgentErrorCodes.GroupConflict,
                "El cambio crearia un ciclo: la sesion es ancestro del padre propuesto.");
        if (chain.Count > maxDepth)
            throw new AgentException(AgentErrorCodes.GroupConflict,
                $"El arbol superaria la profundidad maxima ({maxDepth}).");
    }

    // Pertenencia de una sesion NUEVA, dentro de la transaccion de alta (antes del INSERT):
    //  - con padre: hereda su grupo; si el padre no tenia, se le une al pedido o se le crea uno;
    //  - sin padre y con grupo: raiz del grupo (coordinador externo sin sesion propia).
    // Devuelve el grupo efectivo (o null si la sesion no pide cooperacion).
    internal static async Task<AgentsGroupData?> ApplyNewSessionMembershipAsync(DbConnection conn,
        DbTransaction tx, AgentSessionDatabase sessions, AgentsGroupDatabase groups, AgentSessionData session,
        int maxDepth, CancellationToken ct)
    {
        if (session.AgentsGroupID is null && session.ParentInternalSessionId is null)
            return null;
        if (!await AgentGroupSchema.IsAvailableAsync(conn, tx, ct)) throw Unavailable();

        var owner = session.OwnerUserId;
        await sessions.LockOwnerTreeAsync(conn, tx, owner, ct);

        AgentsGroupData? requested = null;
        if (session.AgentsGroupID is int requestedId)
            requested = await groups.GetAsync(conn, tx, owner, requestedId, ct) ?? throw GroupNotFound();

        if (session.ParentInternalSessionId is not { } parentId)
        {
            await groups.TouchAsync(conn, tx, owner, requested!.AgentsGroupID, ct);
            return requested;
        }

        var parent = await sessions.GetForUpdateAsync(conn, tx, parentId, ct);
        if (parent is null || !string.Equals(parent.OwnerUserId, owner, StringComparison.OrdinalIgnoreCase))
            throw new AgentException(AgentErrorCodes.SessionNotFound, "La sesion padre no existe.");

        // La cadena empieza en el padre: el hijo nace a profundidad chain.Count (raiz = 0).
        var limit = Math.Max(1, maxDepth);
        var chain = await sessions.GetAncestorChainAsync(conn, tx, owner, parentId, limit + 1, ct);
        if (chain.Count > limit)
            throw new AgentException(AgentErrorCodes.GroupConflict,
                $"El hijo superaria la profundidad maxima del arbol ({limit}).");

        AgentsGroupData group;
        if (parent.AgentsGroupID is int parentGroupId)
        {
            if (requested is not null && requested.AgentsGroupID != parentGroupId)
                throw new AgentException(AgentErrorCodes.GroupConflict,
                    "El padre pertenece a otro grupo: un hijo hereda el grupo de su padre.");
            group = requested ?? await groups.GetAsync(conn, tx, owner, parentGroupId, ct) ?? throw GroupNotFound();
        }
        else
        {
            // Padre legacy sin grupo: su primer hijo los une. Nombre determinista por padre para que
            // un reintento o una carrera no creen dos grupos para el mismo arbol.
            group = requested ?? await GetOrCreateTreeGroupAsync(conn, tx, groups, owner, parent, ct);
            var assigned = await sessions.AssignGroupIfMissingAsync(conn, tx, owner, parentId, group.AgentsGroupID, ct);
            if (assigned != group.AgentsGroupID)
                throw new AgentException(AgentErrorCodes.GroupConflict,
                    "El padre se unio a otro grupo mientras se creaba el hijo; reintenta.");
        }

        session.AgentsGroupID = group.AgentsGroupID;
        await groups.TouchAsync(conn, tx, owner, group.AgentsGroupID, ct);
        return group;
    }

    private static async Task<AgentsGroupData> GetOrCreateTreeGroupAsync(DbConnection conn, DbTransaction tx,
        AgentsGroupDatabase groups, string owner, AgentSessionData parent, CancellationToken ct)
    {
        var name = "arbol " + parent.InternalSessionId;
        var existing = await groups.GetByNameAsync(conn, tx, owner, name, ct);
        if (existing is not null) return existing;
        var description = "Creado al arrancar el primer hijo de " +
                          (string.IsNullOrWhiteSpace(parent.Title) ? parent.InternalSessionId : parent.Title);
        var id = await groups.InsertAsync(conn, tx, owner, name,
            AgentGroupRules.NormalizeDescription(description.Length > AgentGroupRules.MaxDescriptionLength
                ? description[..AgentGroupRules.MaxDescriptionLength]
                : description),
            AgentsGroupMessagePolicies.Group, null, ct);
        return await groups.GetAsync(conn, tx, owner, id, ct)
            ?? throw new InvalidOperationException("El grupo no existe tras crearlo.");
    }

    // ============================ contexto ============================

    public async Task<GetAgentGroupContextRs> GetContextAsync(GetAgentGroupContextRq rq, CancellationToken ct = default)
    {
        var internalId = string.IsNullOrWhiteSpace(rq.InternalSessionId) ? null : rq.InternalSessionId.Trim();
        if (internalId is null && rq.AgentsGroupID is null)
            throw new InvalidOperationException("InternalSessionId o AgentsGroupID es obligatorio.");
        var maxMembers = rq.MaxMembers ?? DefaultRoster;
        if (maxMembers is < 1 or > AgentSessionDatabase.MaxGroupRoster)
            throw new ArgumentOutOfRangeException(nameof(rq.MaxMembers));

        await using var conn = await OpenWithGroupsAsync(ct);
        AgentSessionData? self = null;
        var verified = false;
        if (internalId is not null)
        {
            self = OwnedOrNotFound(await _sessions.GetByInternalIdAsync(conn, internalId, ct));
            if (!string.IsNullOrWhiteSpace(rq.SessionToken))
            {
                // Un token que no es de esta sesion no rebaja a "vista del propietario" en silencio:
                // quien lo manda cree identificarse y debe saber que no lo ha conseguido.
                if (_credentials is null || !_credentials.VerifySessionToken(Owner, self.InternalSessionId, rq.SessionToken))
                    throw new AgentException(AgentErrorCodes.SenderIdentityInvalid,
                        "SessionToken no corresponde a la sesion indicada.");
                verified = true;
            }
            if (rq.AgentsGroupID is not null && rq.AgentsGroupID != self.AgentsGroupID)
                throw new AgentException(AgentErrorCodes.GroupConflict, "La sesion no pertenece a ese grupo.");
        }

        var rs = new GetAgentGroupContextRs { IdentityVerified = verified };
        var groupId = self is not null ? self.AgentsGroupID : rq.AgentsGroupID;
        if (groupId is null)
        {
            // Sesion suelta (legacy): no hay grupo ni arbol; se devuelve su propia ficha.
            if (self is not null) rs.Self = Member(self, self, null);
            return rs;
        }

        var group = await _groups.GetAsync(conn, null, Owner, groupId.Value, ct) ?? throw GroupNotFound();
        rs.Group = group;
        rs.MessagePolicy = group.MessagePolicy;

        var (members, total) = await _sessions.ListGroupMembersAsync(conn, Owner, group.AgentsGroupID,
            AgentSessionDatabase.MaxGroupRoster, ct);
        var byId = members.ToDictionary(m => m.InternalSessionId, StringComparer.Ordinal);

        if (self is not null)
        {
            // La fila del roster es la misma sesion sin Prompt: la de la lectura completa manda.
            byId[self.InternalSessionId] = self;
            rs.Self = Member(self, self, group);
            if (self.ParentInternalSessionId is { } parentId)
            {
                var parent = byId.GetValueOrDefault(parentId)
                    ?? await _sessions.GetByInternalIdAsync(conn, parentId, ct);
                if (parent is not null && string.Equals(parent.OwnerUserId, Owner, StringComparison.OrdinalIgnoreCase))
                    rs.Parent = Member(parent, self, group);
            }
            rs.Children = byId.Values
                .Where(m => string.Equals(m.ParentInternalSessionId, self.InternalSessionId, StringComparison.Ordinal))
                .OrderBy(m => m.CreatedAt).Select(m => Member(m, self, group)).ToList();
            rs.Siblings = byId.Values
                .Where(m => !string.Equals(m.InternalSessionId, self.InternalSessionId, StringComparison.Ordinal) &&
                            string.Equals(m.ParentInternalSessionId, self.ParentInternalSessionId, StringComparison.Ordinal))
                .OrderBy(m => m.CreatedAt).Select(m => Member(m, self, group)).ToList();
        }

        // El arbol se calcula con todo el grupo (para profundidades y recuentos de hijos reales) y
        // despues se filtra y se corta el roster que se devuelve.
        var tree = AgentGroupRules.BuildTree(byId.Values.OrderBy(m => m.CreatedAt)
            .ThenBy(m => m.InternalSessionId, StringComparer.Ordinal).ToList());
        var visible = tree
            .Where(m => rq.IncludeCompleted || !AgentGroupRules.IsTerminal(m.Status) ||
                        (self is not null && (m.InternalSessionId == self.InternalSessionId ||
                                              m.InternalSessionId == self.ParentInternalSessionId)))
            .ToList();
        foreach (var member in visible) Decorate(member, self, byId, group);
        rs.RosterTotal = Math.Max(total, byId.Count);
        rs.RosterTruncated = visible.Count > maxMembers || total > members.Count;
        rs.Roster = visible.Take(maxMembers).ToList();

        foreach (var member in rs.Roster)
        {
            if (member.AgentRole is { } role) AddIndex(rs.Roles, role, member.InternalSessionId);
            foreach (var capability in member.AgentCapabilities)
                AddIndex(rs.Capabilities, capability, member.InternalSessionId);
        }
        return rs;
    }

    private static void AddIndex(Dictionary<string, List<string>> index, string key, string internalSessionId)
    {
        if (!index.TryGetValue(key, out var sessions)) index[key] = sessions = [];
        sessions.Add(internalSessionId);
    }

    private static AgentGroupMemberData Member(AgentSessionData session, AgentSessionData viewer, AgentsGroupData? group)
    {
        var member = AgentGroupRules.ToMember(session);
        member.Relation = AgentGroupRules.Relation(viewer, session);
        if (group is not null && member.Relation != "self")
            member.CanMessage = AgentGroupRules.CanMessage(group.MessagePolicy, viewer, session);
        return member;
    }

    private static void Decorate(AgentGroupMemberData member, AgentSessionData? self,
        IReadOnlyDictionary<string, AgentSessionData> byId, AgentsGroupData group)
    {
        if (self is null || !byId.TryGetValue(member.InternalSessionId, out var session)) return;
        member.Relation = AgentGroupRules.Relation(self, session);
        member.CanMessage = member.Relation == "self" ? null : AgentGroupRules.CanMessage(group.MessagePolicy, self, session);
    }

    // ============================ helpers ============================

    private async Task<DbConnection> OpenWithGroupsAsync(CancellationToken ct)
    {
        var conn = await _factory.OpenAsync(ct);
        try
        {
            if (!await AgentGroupSchema.IsAvailableAsync(conn, null, ct)) throw Unavailable();
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private AgentSessionData OwnedOrNotFound(AgentSessionData? session, string message = "La sesion no existe.")
        => session is not null && string.Equals(session.OwnerUserId, Owner, StringComparison.OrdinalIgnoreCase)
            ? session
            : throw new AgentException(AgentErrorCodes.SessionNotFound, message);

    private static AgentException GroupNotFound()
        => new(AgentErrorCodes.GroupNotFound, "El grupo no existe.");

    internal static AgentException Unavailable()
        => new(AgentErrorCodes.GroupsUnavailable,
            "Los grupos de agentes requieren la migracion 118_AgentsGroup, que aun no esta aplicada.");
}
