using System.Collections.Concurrent;
using System.Threading.Channels;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Core.Services.Agents.Todos;

namespace OwlAgents.Core.Services.Agents;

// Empuje en proceso de los cambios de sesion hacia los clientes conectados (SSE /sessions/events):
// lo que deja a OwlDesktop y OwlMobile pintar el spinner de una sesion en cuanto arranca, aunque la
// haya lanzado otro cliente (MCP, CLI, el otro dispositivo).
//
// Un unico proceso escribe owl.AgentSession (los runtimes remotos entran por el hub de esta misma
// API), asi que basta un bus en memoria: sin SQL extra ni tablas de outbox. Es una pista, no la
// fuente de verdad: el cliente relee la lista al (re)conectar y ante un "resync", asi que un evento
// perdido (desconexion, cola llena) solo retrasa el repintado hasta ese releer.
public sealed record AgentSessionChange(AgentSessionData? Session, SessionStatus? PreviousStatus)
{
    // Sin sesion = cambio masivo o cola desbordada: el cliente debe releer la lista entera.
    public bool IsResync => Session is null;
}

public interface IAgentSessionChangeFeed
{
    AgentSessionChangeSubscription Subscribe(string ownerUserId);

    // Solo llega a los suscriptores del propietario de la sesion.
    void Publish(AgentSessionData session, SessionStatus? previousStatus);

    // Para cambios que tocan sesiones sin propietario conocido (maquina caida): llega a todos.
    void PublishResync();
}

public sealed class AgentSessionChangeSubscription : IDisposable
{
    // Holgura de sobra para rafagas (arranque de un pool de agentes). Si se llena, no se bloquea al
    // publicador: se marca el desborde y el stream manda un resync al vaciar.
    internal const int Capacity = 256;

    private readonly Channel<AgentSessionChange> _channel = Channel.CreateBounded<AgentSessionChange>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly Action<AgentSessionChangeSubscription> _onDispose;
    private int _overflowed;
    private int _disposed;

    internal AgentSessionChangeSubscription(string ownerUserId, Action<AgentSessionChangeSubscription> onDispose)
    {
        OwnerUserId = ownerUserId;
        _onDispose = onDispose;
    }

    public string OwnerUserId { get; }

    public ChannelReader<AgentSessionChange> Reader => _channel.Reader;

    // true una sola vez por desborde: el lector lo traduce en un resync.
    public bool TakeOverflow() => Interlocked.Exchange(ref _overflowed, 0) == 1;

    internal void Offer(AgentSessionChange change)
    {
        if (!_channel.Writer.TryWrite(change)) Interlocked.Exchange(ref _overflowed, 1);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _channel.Writer.TryComplete();
        _onDispose(this);
    }
}

public sealed class AgentSessionChangeFeed : IAgentSessionChangeFeed
{
    // El evento lleva el resumen de la fila, no el prompt entero (puede pesar megas): basta para
    // titular una sesion nueva en la lista. Metadata no viaja.
    internal const int PromptPreviewLength = 500;

    private readonly ConcurrentDictionary<AgentSessionChangeSubscription, byte> _subscriptions = new();

    public int SubscriberCount => _subscriptions.Count;

    public AgentSessionChangeSubscription Subscribe(string ownerUserId)
    {
        var subscription = new AgentSessionChangeSubscription(ownerUserId ?? "",
            item => _subscriptions.TryRemove(item, out _));
        _subscriptions.TryAdd(subscription, 0);
        return subscription;
    }

    public void Publish(AgentSessionData session, SessionStatus? previousStatus)
    {
        if (_subscriptions.IsEmpty) return;
        // Copia: el Business sigue mutando su instancia despues de publicar.
        var change = new AgentSessionChange(Snapshot(session), previousStatus);
        foreach (var subscription in _subscriptions.Keys)
            if (string.Equals(subscription.OwnerUserId, session.OwnerUserId, StringComparison.OrdinalIgnoreCase))
                subscription.Offer(change);
    }

    public void PublishResync()
    {
        var change = new AgentSessionChange(null, null);
        foreach (var subscription in _subscriptions.Keys)
            subscription.Offer(change);
    }

    internal static AgentSessionData Snapshot(AgentSessionData source) => new()
    {
        InternalSessionId = source.InternalSessionId,
        MachineId = source.MachineId,
        OwnerUserId = source.OwnerUserId,
        IdempotencyKey = source.IdempotencyKey,
        ExternalSessionId = source.ExternalSessionId,
        Provider = source.Provider,
        Repo = source.Repo,
        Worktree = source.Worktree,
        Prompt = source.Prompt.Length <= PromptPreviewLength ? source.Prompt : source.Prompt[..PromptPreviewLength],
        Status = source.Status,
        StatusReason = source.StatusReason,
        LastSeq = source.LastSeq,
        CreatedAt = source.CreatedAt,
        StartedAt = source.StartedAt,
        EndedAt = source.EndedAt,
        LlmTypeID = source.LlmTypeID,
        PromptID = source.PromptID,
        Thinking = source.Thinking,
        ExternalRefType = source.ExternalRefType,
        ExternalRefId = source.ExternalRefId,
        Metadata = null,
        Title = source.Title,
        WorkspaceId = source.WorkspaceId,
        TodoSummary = source.TodoSummary is null ? null : AgentTodoSummaryBuilder.Compact(source.TodoSummary)
    };
}
