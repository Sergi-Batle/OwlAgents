using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OwlAgents.Contracts.Agents;
using OwlAgents.Database.Datas.Agents;

namespace OwlAgents.Core.Services.Agents;

public enum AgentQuestionDeliveryKind
{
    Answer,
    Cancel,
    Lost
}

/// <summary>
/// Lo que el proceso del proveedor debe escribir en su protocolo nativo. El texto secreto vive
/// solo aqui, en memoria, hasta que el manager lo entrega o el callback se pierde.
/// </summary>
public sealed class AgentQuestionDelivery
{
    public AgentQuestionDeliveryKind Kind { get; init; }
    public string QuestionRequestId { get; init; } = "";
    public IReadOnlyList<AgentQuestionAnswerData> Answers { get; init; } = [];
    public bool Replayable { get; init; }
    public string? Reason { get; init; }
}

public sealed class AgentQuestionLease
{
    public AgentQuestionData Question { get; init; } = new();
    public Task<AgentQuestionDelivery> Delivery { get; init; } = Task.FromResult(new AgentQuestionDelivery());
    public bool Created { get; init; }
}

public sealed class AgentQuestionRegistration
{
    public required string InternalSessionId { get; init; }
    public required string Provider { get; init; }
    public required string CorrelationId { get; init; }
    public string? Method { get; init; }
    public string? ThreadId { get; init; }
    public string? TurnId { get; init; }
    public string? ItemId { get; init; }
    public string? ToolUseId { get; init; }
    public int? TimeoutMs { get; init; }
    public required IReadOnlyList<AgentQuestionItemData> Questions { get; init; }
}

public interface IAgentQuestionCoordinator
{
    AgentQuestionLease Register(AgentQuestionRegistration registration);
    IReadOnlyList<AgentQuestionData> List(string internalSessionId, bool includeResolved);
    AnswerAgentQuestionRs Answer(string internalSessionId, AnswerAgentQuestionRq request);
    AnswerAgentQuestionRs Cancel(string internalSessionId, CancelAgentQuestionRq request);
    void AbandonSession(string internalSessionId, string reason);
    void AbandonCorrelation(string internalSessionId, string correlationId, string reason);
    void NoteDeliveryFailed(string questionRequestId, string reason);
}

public sealed class AgentQuestionCoordinator : IAgentQuestionCoordinator
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LiveQuestion> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _byCorrelation = new(StringComparer.Ordinal);
    private readonly IAgentQuestionStore? _store;
    private readonly ILogger<AgentQuestionCoordinator>? _logger;

    public AgentQuestionCoordinator(IAgentQuestionStore? store = null, ILogger<AgentQuestionCoordinator>? logger = null)
    {
        _store = store;
        _logger = logger;
    }

    public AgentQuestionLease Register(AgentQuestionRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var sessionId = Required(registration.InternalSessionId, "InternalSessionId");
        var provider = Required(registration.Provider, "Provider");
        var correlation = Required(registration.CorrelationId, "CorrelationId");
        if (registration.Questions is not { Count: > 0 })
            throw new AgentException(AgentErrorCodes.Validation, "La pregunta nativa no trae preguntas.");

        lock (_gate)
        {
            var key = CorrelationKey(sessionId, provider, correlation);
            if (_byCorrelation.TryGetValue(key, out var existingId) && _byId.TryGetValue(existingId, out var existing))
            {
                return new AgentQuestionLease
                {
                    Question = existing.PublicView(),
                    Delivery = existing.Completion.Task,
                    Created = false
                };
            }

            var id = Guid.NewGuid().ToString("N");
            var live = new LiveQuestion
            {
                Data = new AgentQuestionData
                {
                    QuestionRequestId = id,
                    InternalSessionId = sessionId,
                    Provider = provider,
                    CorrelationId = correlation,
                    Method = Trim(registration.Method),
                    ThreadId = Trim(registration.ThreadId),
                    TurnId = Trim(registration.TurnId),
                    ItemId = Trim(registration.ItemId),
                    ToolUseId = Trim(registration.ToolUseId),
                    State = AgentQuestionStates.Pending,
                    Replayable = true,
                    HasSecret = registration.Questions.Any(question => question.Secret),
                    CreatedAt = DateTime.UtcNow,
                    TimeoutMs = registration.TimeoutMs,
                    Questions = registration.Questions.Select(CloneQuestion).ToList()
                }
            };
            _byId[id] = live;
            _byCorrelation[key] = id;
            Persist(live, answerJson: null);
            _logger?.LogInformation(
                "Pregunta nativa pendiente {Question} proveedor={Provider} sesion={Session} metodo={Method}.",
                id, provider, sessionId, live.Data.Method);
            return new AgentQuestionLease
            {
                Question = live.PublicView(),
                Delivery = live.Completion.Task,
                Created = true
            };
        }
    }

    public IReadOnlyList<AgentQuestionData> List(string internalSessionId, bool includeResolved)
    {
        var sessionId = Required(internalSessionId, "InternalSessionId");
        lock (_gate)
        {
            return _byId.Values
                .Where(item => string.Equals(item.Data.InternalSessionId, sessionId, StringComparison.Ordinal))
                .Where(item => includeResolved || item.Data.State == AgentQuestionStates.Pending)
                .OrderBy(item => item.Data.CreatedAt)
                .Select(item => item.PublicView())
                .ToList();
        }
    }

    public AnswerAgentQuestionRs Answer(string internalSessionId, AnswerAgentQuestionRq request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Cancel)
        {
            return Cancel(internalSessionId, new CancelAgentQuestionRq
            {
                InternalSessionId = internalSessionId,
                QuestionRequestId = request.QuestionRequestId,
                IdempotencyKey = request.IdempotencyKey
            });
        }

        var live = FindOwned(internalSessionId, request.QuestionRequestId);
        var normalized = NormalizeAnswers(live, request.Answers ?? []);
        var fingerprint = Fingerprint(normalized);
        lock (_gate)
        {
            if (live.Data.State == AgentQuestionStates.ProviderLost)
                return Lost(live, "El callback nativo ya no existe; no se reinyecta la respuesta.");
            if (live.Data.State is AgentQuestionStates.Answered or AgentQuestionStates.Cancelled)
                return DuplicateOrConflict(live, fingerprint, request.IdempotencyKey, expectCancel: false);

            live.Fingerprint = fingerprint;
            live.IdempotencyKey = Trim(request.IdempotencyKey);
            live.Answers = normalized;
            Complete(live, AgentQuestionStates.Answered, AgentQuestionDeliveryKind.Answer, "answered");
            return Applied(live, "Respuesta aceptada. El turno nativo continua si el proceso del proveedor sigue vivo.");
        }
    }

    public AnswerAgentQuestionRs Cancel(string internalSessionId, CancelAgentQuestionRq request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var live = FindOwned(internalSessionId, request.QuestionRequestId);
        const string fingerprint = "cancel";
        lock (_gate)
        {
            if (live.Data.State == AgentQuestionStates.ProviderLost)
                return Lost(live, "El callback nativo ya no existe; la cancelacion no se reinyecta.");
            if (live.Data.State is AgentQuestionStates.Answered or AgentQuestionStates.Cancelled)
                return DuplicateOrConflict(live, fingerprint, request.IdempotencyKey, expectCancel: true);

            live.Fingerprint = fingerprint;
            live.IdempotencyKey = Trim(request.IdempotencyKey);
            live.Answers = [];
            Complete(live, AgentQuestionStates.Cancelled, AgentQuestionDeliveryKind.Cancel, "cancelled");
            return Applied(live, "Pregunta cancelada en el protocolo nativo. El turno no se mata.");
        }
    }

    public void AbandonSession(string internalSessionId, string reason)
    {
        if (string.IsNullOrWhiteSpace(internalSessionId)) return;
        List<LiveQuestion> pending;
        lock (_gate)
        {
            pending = _byId.Values
                .Where(item => string.Equals(item.Data.InternalSessionId, internalSessionId, StringComparison.Ordinal)
                    && item.Data.State == AgentQuestionStates.Pending)
                .ToList();
            foreach (var live in pending)
                Lose(live, reason);
        }
        _store?.MarkSessionLost(internalSessionId, Truncate(reason));
    }

    public void AbandonCorrelation(string internalSessionId, string correlationId, string reason)
    {
        if (string.IsNullOrWhiteSpace(internalSessionId) || string.IsNullOrWhiteSpace(correlationId)) return;
        lock (_gate)
        {
            var match = _byId.Values.FirstOrDefault(item =>
                string.Equals(item.Data.InternalSessionId, internalSessionId, StringComparison.Ordinal)
                && string.Equals(item.Data.CorrelationId, correlationId, StringComparison.Ordinal)
                && item.Data.State == AgentQuestionStates.Pending);
            if (match is not null) Lose(match, reason);
        }
    }

    public void NoteDeliveryFailed(string questionRequestId, string reason)
    {
        if (string.IsNullOrWhiteSpace(questionRequestId)) return;
        lock (_gate)
        {
            if (!_byId.TryGetValue(questionRequestId, out var live)) return;
            live.Data.State = AgentQuestionStates.ProviderLost;
            live.Data.Replayable = false;
            live.Data.Resolution = "delivery_failed";
            live.Data.ResolvedAt ??= DateTime.UtcNow;
            live.Answers = [];
            Persist(live, answerJson: null);
            _logger?.LogWarning(
                "No se pudo entregar la pregunta {Question} al proveedor: {Reason}",
                questionRequestId, Truncate(reason));
        }
    }

    private LiveQuestion FindOwned(string internalSessionId, string questionRequestId)
    {
        var sessionId = Required(internalSessionId, "InternalSessionId");
        var questionId = Required(questionRequestId, "QuestionRequestId");
        lock (_gate)
        {
            if (!_byId.TryGetValue(questionId, out var live) ||
                !string.Equals(live.Data.InternalSessionId, sessionId, StringComparison.Ordinal))
                throw new AgentException(AgentErrorCodes.QuestionNotFound, "La pregunta no existe.");
            return live;
        }
    }

    private AnswerAgentQuestionRs DuplicateOrConflict(LiveQuestion live, string fingerprint, string? idempotencyKey, bool expectCancel)
    {
        var sameKind = expectCancel
            ? live.Data.State == AgentQuestionStates.Cancelled
            : live.Data.State == AgentQuestionStates.Answered;
        var sameKey = string.IsNullOrWhiteSpace(idempotencyKey) ||
                      string.Equals(live.IdempotencyKey, idempotencyKey.Trim(), StringComparison.Ordinal);
        if (sameKind && live.Fingerprint == fingerprint && sameKey)
        {
            return new AnswerAgentQuestionRs
            {
                Question = live.PublicView(),
                Applied = false,
                Replayable = live.Data.Replayable,
                Code = "duplicate",
                Note = "La misma resolucion ya se aplico. No se reescribe el protocolo."
            };
        }

        throw new AgentException(AgentErrorCodes.QuestionConflict,
            "La pregunta ya se resolvio con otra respuesta.");
    }

    private static AnswerAgentQuestionRs Lost(LiveQuestion live, string note) => new()
    {
        Question = live.PublicView(),
        Applied = false,
        Replayable = false,
        Code = AgentQuestionStates.ProviderLost,
        Note = note
    };

    private AnswerAgentQuestionRs Applied(LiveQuestion live, string note) => new()
    {
        Question = live.PublicView(),
        Applied = true,
        Replayable = live.Data.Replayable,
        Note = note
    };

    private void Complete(LiveQuestion live, string state, AgentQuestionDeliveryKind kind, string resolution)
    {
        live.Data.State = state;
        live.Data.Resolution = resolution;
        live.Data.ResolvedAt = DateTime.UtcNow;
        live.Data.Replayable = true;
        var answers = live.Data.HasSecret ? [] : live.Answers;
        Persist(live, live.Data.HasSecret ? null : SerializeAnswers(answers));
        live.Completion.TrySetResult(new AgentQuestionDelivery
        {
            Kind = kind,
            QuestionRequestId = live.Data.QuestionRequestId,
            Answers = live.Answers,
            Replayable = true
        });
        live.Answers = live.Data.HasSecret ? [] : live.Answers;
    }

    private void Lose(LiveQuestion live, string reason)
    {
        live.Data.State = AgentQuestionStates.ProviderLost;
        live.Data.Replayable = false;
        live.Data.Resolution = "provider_lost";
        live.Data.ResolvedAt = DateTime.UtcNow;
        live.Answers = [];
        Persist(live, answerJson: null);
        live.Completion.TrySetResult(new AgentQuestionDelivery
        {
            Kind = AgentQuestionDeliveryKind.Lost,
            QuestionRequestId = live.Data.QuestionRequestId,
            Replayable = false,
            Reason = Truncate(reason)
        });
        _logger?.LogInformation(
            "Pregunta {Question} marcada provider_lost. No hay replay del callback.",
            live.Data.QuestionRequestId);
    }

    private void Persist(LiveQuestion live, string? answerJson)
    {
        if (_store is null) return;
        var row = new AgentQuestionRow
        {
            QuestionRequestId = live.Data.QuestionRequestId,
            InternalSessionId = live.Data.InternalSessionId,
            Provider = live.Data.Provider,
            CorrelationId = live.Data.CorrelationId,
            Method = live.Data.Method,
            ThreadId = live.Data.ThreadId,
            TurnId = live.Data.TurnId,
            ItemId = live.Data.ItemId,
            ToolUseId = live.Data.ToolUseId,
            State = live.Data.State,
            Replayable = live.Data.Replayable,
            HasSecret = live.Data.HasSecret,
            SchemaJson = JsonSerializer.Serialize(live.Data.Questions),
            AnswerJson = live.Data.HasSecret ? null : answerJson,
            AnswerHash = live.Fingerprint,
            IdempotencyKey = live.IdempotencyKey,
            CreatedAt = live.Data.CreatedAt,
            ResolvedAt = live.Data.ResolvedAt,
            Resolution = live.Data.Resolution,
            TimeoutMs = live.Data.TimeoutMs
        };
        _ = Task.Run(() => _store.Upsert(row));
    }

    private static List<AgentQuestionAnswerData> NormalizeAnswers(LiveQuestion live, IReadOnlyList<AgentQuestionAnswerData> answers)
    {
        var byId = (answers ?? [])
            .GroupBy(answer => answer.QuestionId ?? "", StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.Ordinal);
        var normalized = new List<AgentQuestionAnswerData>();
        foreach (var question in live.Data.Questions)
        {
            byId.TryGetValue(question.QuestionId, out var supplied);
            var selected = (supplied?.Selected ?? [])
                .Select(value => value?.Trim())
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var text = string.IsNullOrWhiteSpace(supplied?.Text) ? null : supplied!.Text;
            if (selected.Count > 1 && !question.MultiSelect)
                throw new AgentException(AgentErrorCodes.Validation,
                    $"La pregunta '{question.QuestionId}' no admite seleccion multiple.");

            var labels = new List<string>();
            foreach (var token in selected)
            {
                var label = MatchOption(question, token);
                if (label is null)
                    throw new AgentException(AgentErrorCodes.Validation,
                        $"Opcion no valida en '{question.QuestionId}'.");
                if (!labels.Contains(label, StringComparer.Ordinal)) labels.Add(label);
            }

            var freeformSentinel = labels.Any(label => IsFreeformSentinel(label));
            if (labels.Count > 0 && text is not null && !freeformSentinel)
                throw new AgentException(AgentErrorCodes.Validation,
                    $"La pregunta '{question.QuestionId}' no admite opcion y texto a la vez.");
            if (labels.Count == 0 && text is null && !question.AllowEmpty)
                throw new AgentException(AgentErrorCodes.Validation,
                    $"Falta respuesta para '{question.QuestionId}'.");
            if (labels.Count == 0 && text is not null && question.Options.Count > 0 && !question.AllowFreeform)
                throw new AgentException(AgentErrorCodes.Validation,
                    $"La pregunta '{question.QuestionId}' no admite texto libre.");

            normalized.Add(new AgentQuestionAnswerData
            {
                QuestionId = question.QuestionId,
                Selected = labels,
                Text = text
            });
        }

        if (byId.Keys.Any(key => live.Data.Questions.All(question => question.QuestionId != key)))
            throw new AgentException(AgentErrorCodes.Validation, "Hay respuestas para preguntas que no existen.");
        return normalized;
    }

    private static string? MatchOption(AgentQuestionItemData question, string token)
    {
        var exact = question.Options.FirstOrDefault(option => option.Label == token);
        if (exact is not null) return exact.Label;
        var ignore = question.Options.FirstOrDefault(option =>
            string.Equals(option.Label, token, StringComparison.OrdinalIgnoreCase));
        if (ignore is not null) return ignore.Label;
        if (int.TryParse(token, out var index) && index >= 1 && index <= question.Options.Count)
            return question.Options[index - 1].Label;
        return null;
    }

    internal static bool IsFreeformSentinel(string? label) =>
        string.Equals(label?.Trim(), "Type something.", StringComparison.OrdinalIgnoreCase);

    private static string Fingerprint(IReadOnlyList<AgentQuestionAnswerData> answers)
    {
        var canonical = JsonSerializer.Serialize(answers.Select(answer => new
        {
            answer.QuestionId,
            selected = answer.Selected.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            text = answer.Text ?? ""
        }));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static string? SerializeAnswers(IReadOnlyList<AgentQuestionAnswerData> answers) =>
        answers.Count == 0 ? null : JsonSerializer.Serialize(answers);

    private static AgentQuestionItemData CloneQuestion(AgentQuestionItemData question) => new()
    {
        QuestionId = question.QuestionId,
        Question = question.Question,
        Header = question.Header,
        MultiSelect = question.MultiSelect,
        AllowFreeform = question.AllowFreeform,
        Secret = question.Secret,
        AllowEmpty = question.AllowEmpty,
        Placeholder = question.Placeholder,
        Options = question.Options.Select(option => new AgentQuestionOptionData
        {
            Label = option.Label,
            Description = option.Description,
            Preview = option.Preview
        }).ToList()
    };

    private static string CorrelationKey(string sessionId, string provider, string correlation) =>
        sessionId + "\n" + provider + "\n" + correlation;

    private static string Required(string? value, string name) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new AgentException(AgentErrorCodes.Validation, $"{name} es obligatorio.")
            : value.Trim();

    private static string? Trim(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "provider lost" : value.Trim().Length <= 200 ? value.Trim() : value.Trim()[..200];

    private sealed class LiveQuestion
    {
        public AgentQuestionData Data { get; init; } = new();
        public TaskCompletionSource<AgentQuestionDelivery> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Fingerprint { get; set; }
        public string? IdempotencyKey { get; set; }
        public List<AgentQuestionAnswerData> Answers { get; set; } = [];

        public AgentQuestionData PublicView() => new()
        {
            QuestionRequestId = Data.QuestionRequestId,
            InternalSessionId = Data.InternalSessionId,
            Provider = Data.Provider,
            CorrelationId = Data.CorrelationId,
            Method = Data.Method,
            ThreadId = Data.ThreadId,
            TurnId = Data.TurnId,
            ItemId = Data.ItemId,
            ToolUseId = Data.ToolUseId,
            State = Data.State,
            Replayable = Data.Replayable,
            HasSecret = Data.HasSecret,
            CreatedAt = Data.CreatedAt,
            ResolvedAt = Data.ResolvedAt,
            Resolution = Data.Resolution,
            TimeoutMs = Data.TimeoutMs,
            Questions = Data.Questions.Select(CloneQuestion).ToList()
        };
    }
}

public interface IAgentQuestionStore
{
    void Upsert(AgentQuestionRow row);
    void MarkSessionLost(string internalSessionId, string resolution);
}

/// <summary>
/// Persistencia best-effort. Si la migracion 116 no esta aplicada, no tumba el callback en memoria.
/// </summary>
public sealed class SqlAgentQuestionStore : IAgentQuestionStore
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<SqlAgentQuestionStore> _logger;
    private int _missingTable;

    public SqlAgentQuestionStore(IServiceScopeFactory scopes, ILogger<SqlAgentQuestionStore> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    public void Upsert(AgentQuestionRow row) => Run((database, conn, tx, ct) => database.UpsertAsync(conn, tx, row, ct));

    public void MarkSessionLost(string internalSessionId, string resolution) =>
        Run((database, conn, tx, ct) => database.MarkPendingLostAsync(conn, tx, internalSessionId, resolution, ct));

    private void Run(Func<AgentQuestionDatabase, DbConnection, DbTransaction, CancellationToken, Task> action)
    {
        if (Volatile.Read(ref _missingTable) == 1) return;
        try
        {
            using var scope = _scopes.CreateScope();
            var factory = scope.ServiceProvider.GetRequiredService<IAgentDbConnectionFactory>();
            var database = new AgentQuestionDatabase();
            using var conn = factory.OpenAsync(CancellationToken.None).GetAwaiter().GetResult();
            using var tx = conn.BeginTransaction();
            action(database, conn, (DbTransaction)tx, CancellationToken.None).GetAwaiter().GetResult();
            tx.Commit();
        }
        catch (DbException ex) when (AgentDbErrors.IsMissingTable(ex))
        {
            if (Interlocked.Exchange(ref _missingTable, 1) == 0)
                _logger.LogWarning("owl.AgentQuestion no existe (migracion 116 sin aplicar). Las preguntas siguen solo en memoria.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Persistencia de pregunta nativa omitida.");
        }
    }
}
