using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

// Reglas de transicion de las esperas durables sin SQL: el ancla del turno, las preguntas nativas,
// la inactividad diagnostica y los cierres. Cada vuelta es lo que el coordinador leyo de la sesion.
public sealed class AgentWaitEvaluatorTests
{
    private static readonly DateTime T0 = new(2026, 10, 16, 10, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    [Fact]
    public void APreviousIdleNeverCompletesANewTurn()
    {
        var member = Member(anchor: 10);

        // La sesion sigue en el Idle de ANTES del turno y solo esta la burbuja del usuario (Seq 11).
        var first = Evaluate(member, Observe(SessionStatus.Idle, maxSeq: 11, progressSeq: null), T0);

        Assert.Empty(first);
        Assert.Equal(AgentWaitMemberStates.Pending, member.State);
        Assert.False(member.ProgressSeen);
        Assert.Equal(11, member.LastObservedSeq);

        var second = Evaluate(member, Observe(SessionStatus.Running, maxSeq: 13, progressSeq: 13), T0.AddSeconds(5));
        Assert.Equal([AgentWaitEventTypes.Started, AgentWaitEventTypes.Progressed], second.Select(e => e.Type));

        var third = Evaluate(member, Observe(SessionStatus.Idle, maxSeq: null, progressSeq: null), T0.AddSeconds(10));
        var completed = Assert.Single(third);
        Assert.Equal(AgentWaitEventTypes.Completed, completed.Type);
        Assert.Equal(13, completed.SourceSeq);
        Assert.Equal(AgentWaitMemberStates.Completed, member.State);
    }

    [Fact]
    public void AFastTurnObservedOnlyAfterItEndedStillCompletes()
    {
        var member = Member(anchor: 4);

        var events = Evaluate(member, Observe(SessionStatus.Completed, maxSeq: 9, progressSeq: 9), T0);

        Assert.Equal(
            [AgentWaitEventTypes.Started, AgentWaitEventTypes.Progressed, AgentWaitEventTypes.Completed],
            events.Select(e => e.Type));
    }

    [Theory]
    [InlineData(SessionStatus.Stopped, AgentWaitEventTypes.Stopped, AgentWaitMemberStates.Stopped)]
    [InlineData(SessionStatus.Failed, AgentWaitEventTypes.Failed, AgentWaitMemberStates.Failed)]
    public void HardStopsCloseImmediatelyWithoutProgress(SessionStatus status, string type, string state)
    {
        var member = Member(anchor: 3);

        var events = Evaluate(member, Observe(status, maxSeq: null, progressSeq: null), T0);

        var terminal = Assert.Single(events);
        Assert.Equal(type, terminal.Type);
        Assert.Equal("before_progress", terminal.Detail);
        Assert.Equal(state, member.State);
        // Un miembro terminal no vuelve a producir eventos.
        Assert.Empty(Evaluate(member, Observe(SessionStatus.Running, 9, 9), T0.AddSeconds(5)));
    }

    [Fact]
    public void UnknownStatusKeepsWaiting()
    {
        var member = Member(anchor: 3);

        Assert.Empty(Evaluate(member, Observe(SessionStatus.Unknown, null, null), T0));
        Assert.Equal(AgentWaitMemberStates.Pending, member.State);
    }

    [Fact]
    public void ANativeQuestionPausesAndItsAnswerResumesTheSameTurnWithoutASend()
    {
        var member = Member(anchor: 1);
        Evaluate(member, Observe(SessionStatus.Running, 2, 2), T0);

        var asked = Evaluate(member, Observe(SessionStatus.Running, null, null, "q1"), T0.AddSeconds(5));
        var question = Assert.Single(asked);
        Assert.Equal(AgentWaitEventTypes.WaitingForInput, question.Type);
        Assert.Equal("q1", question.QuestionRequestId);
        Assert.Equal(AgentWaitMemberStates.WaitingForInput, member.State);

        // Reevaluar con la misma pregunta pendiente no repite el evento.
        Assert.Empty(Evaluate(member, Observe(SessionStatus.Running, null, null, "q1"), T0.AddSeconds(10)));

        var resumed = Evaluate(member, Observe(SessionStatus.Running, 3, 3), T0.AddSeconds(15));
        Assert.Contains(resumed, e => e.Type == AgentWaitEventTypes.Resumed && e.QuestionRequestId == "q1");
        Assert.Equal(AgentWaitMemberStates.Running, member.State);

        var done = Evaluate(member, Observe(SessionStatus.Idle, null, null), T0.AddSeconds(20));
        Assert.Equal(AgentWaitEventTypes.Completed, Assert.Single(done).Type);
    }

    [Fact]
    public void AQuestionIsNotIdleEvenWhenTheTurnAlreadyProgressed()
    {
        var member = Member(anchor: 1);

        var events = Evaluate(member, Observe(SessionStatus.Idle, 5, 5, "q9"), T0);

        Assert.Contains(events, e => e.Type == AgentWaitEventTypes.WaitingForInput);
        Assert.DoesNotContain(events, e => e.Type == AgentWaitEventTypes.Completed);
        Assert.Equal(AgentWaitMemberStates.WaitingForInput, member.State);
    }

    [Fact]
    public void InactivityIsADiagnosticOncePerSilenceAndNeverCloses()
    {
        var member = Member(anchor: 1);
        Evaluate(member, Observe(SessionStatus.Running, 2, 2), T0, inactivitySeconds: 60);

        Assert.Empty(Evaluate(member, Observe(SessionStatus.Running, null, null), T0.AddSeconds(30), inactivitySeconds: 60));
        var inactive = Evaluate(member, Observe(SessionStatus.Running, null, null), T0.AddSeconds(61), inactivitySeconds: 60);
        Assert.Equal(AgentWaitEventTypes.Inactive, Assert.Single(inactive).Type);
        Assert.True(member.Inactive);
        Assert.Equal(AgentWaitMemberStates.Running, member.State);
        Assert.Empty(Evaluate(member, Observe(SessionStatus.Running, null, null), T0.AddSeconds(200), inactivitySeconds: 60));

        // Vuelve el progreso: se rearma y una nueva racha de silencio vuelve a avisar.
        Evaluate(member, Observe(SessionStatus.Running, 3, 3), T0.AddSeconds(210), inactivitySeconds: 60);
        Assert.False(member.Inactive);
        var again = Evaluate(member, Observe(SessionStatus.Running, null, null), T0.AddSeconds(280), inactivitySeconds: 60);
        var second = Assert.Single(again);
        Assert.NotEqual(inactive[0].Discriminator, second.Discriminator);
    }

    [Fact]
    public void ProgressEventsAreThrottled()
    {
        var member = Member(anchor: 1);

        Assert.Contains(Evaluate(member, Observe(SessionStatus.Running, 2, 2), T0), e => e.Type == AgentWaitEventTypes.Progressed);
        Assert.DoesNotContain(Evaluate(member, Observe(SessionStatus.Running, 3, 3), T0.AddSeconds(10)),
            e => e.Type == AgentWaitEventTypes.Progressed);
        Assert.Contains(Evaluate(member, Observe(SessionStatus.Running, 4, 4), T0.AddSeconds(61)),
            e => e.Type == AgentWaitEventTypes.Progressed);
        Assert.Equal(4, member.LastProgressSeq);
    }

    [Fact]
    public void AMissingOrForeignSessionFailsTheMemberWithoutTouchingOthers()
    {
        var member = Member(anchor: 1);

        var events = Evaluate(member, new AgentWaitObservation(null, null, null, []), T0);

        Assert.Equal("session_unavailable", Assert.Single(events).Detail);
        Assert.Equal(AgentWaitMemberStates.Failed, member.State);
    }

    [Fact]
    public void WaitStatusAggregatesMembersAndExpiresWithoutClosingSessions()
    {
        var wait = new AgentWaitRow { WaitId = "w", ExpiresAt = T0.AddHours(1), Status = AgentWaitStatuses.Active };
        var done = Member(1);
        done.State = AgentWaitMemberStates.Completed;
        var asking = Member(1);
        asking.State = AgentWaitMemberStates.WaitingForInput;

        Assert.False(AgentWaitEvaluator.ResolveWaitStatus(wait, [done, asking], T0, TimeSpan.FromDays(7)));
        Assert.Equal(AgentWaitStatuses.WaitingForInput, wait.Status);

        Assert.True(AgentWaitEvaluator.ResolveWaitStatus(wait, [done, asking], T0.AddHours(2), TimeSpan.FromDays(7)));
        Assert.Equal(AgentWaitStatuses.Expired, wait.Status);
        Assert.Equal(T0.AddHours(2).AddDays(7), wait.PurgeAfter);
        // El miembro sigue como estaba: expirar la observacion no cambia la sesion.
        Assert.Equal(AgentWaitMemberStates.WaitingForInput, asking.State);

        var all = new AgentWaitRow { WaitId = "w2", ExpiresAt = T0.AddHours(1) };
        Assert.True(AgentWaitEvaluator.ResolveWaitStatus(all, [done], T0, TimeSpan.FromDays(7)));
        Assert.Equal(AgentWaitStatuses.Completed, all.Status);
    }

    [Fact]
    public void TurnRefsMatchTheUserBubbleSourceEventIds()
    {
        // Mismo derivado que usa AgentSessionBusiness para la burbuja del usuario.
        Assert.Equal("user:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", AgentTurnRefs.ForSend("abc"));
        Assert.Equal("user:start:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", AgentTurnRefs.ForStart("abc"));
        Assert.True(AgentTurnRefs.IsValid(AgentTurnRefs.ForStart("k")));
        Assert.False(AgentTurnRefs.IsValid("native:abc"));
        Assert.False(AgentTurnRefs.IsValid("user:abc'; DROP"));
    }

    private static AgentWaitMemberRow Member(long anchor) => new()
    {
        WaitId = "w", MemberId = "m", InternalSessionId = "s", AnchorSeq = anchor, LastObservedSeq = anchor,
        State = AgentWaitMemberStates.Pending, LastProgressAt = T0, UpdatedAt = T0
    };

    private static AgentWaitObservation Observe(SessionStatus status, long? maxSeq, long? progressSeq,
        params string[] questions) => new(status, maxSeq, progressSeq, questions);

    private static IReadOnlyList<AgentWaitTransition> Evaluate(AgentWaitMemberRow member,
        AgentWaitObservation observation, DateTime now, int inactivitySeconds = 0)
        => AgentWaitEvaluator.Evaluate(member, observation, now, inactivitySeconds, Minute);
}
