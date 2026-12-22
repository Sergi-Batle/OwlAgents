using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using OwlAgents.Api.Agents;
using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

// Bus en memoria que alimenta GET /sessions/events: las listas de los clientes encienden el spinner
// en cuanto una sesion arranca, sin sondear.
public sealed class AgentSessionChangeFeedTests
{
    [Fact]
    public void Publish_OnlyReachesSubscribersOfTheSameOwner()
    {
        var feed = new AgentSessionChangeFeed();
        using var mine = feed.Subscribe("owl");
        using var other = feed.Subscribe("otro");

        feed.Publish(Session("s1", owner: "OWL", SessionStatus.Running), SessionStatus.Queued);

        Assert.True(mine.Reader.TryRead(out var change));
        Assert.Equal("s1", change!.Session!.InternalSessionId);
        Assert.Equal(SessionStatus.Running, change.Session.Status);
        Assert.Equal(SessionStatus.Queued, change.PreviousStatus);
        Assert.False(other.Reader.TryRead(out _));
    }

    [Fact]
    public void Publish_SendsALightCopyOfTheRow()
    {
        var feed = new AgentSessionChangeFeed();
        using var subscription = feed.Subscribe("owl");
        var session = Session("s1", "owl", SessionStatus.Queued);
        session.Prompt = new string('x', AgentSessionChangeFeed.PromptPreviewLength + 100);
        session.Metadata = "{\"ticketId\":1}";

        feed.Publish(session, previousStatus: null);
        session.Status = SessionStatus.Failed;

        Assert.True(subscription.Reader.TryRead(out var change));
        Assert.Equal(AgentSessionChangeFeed.PromptPreviewLength, change!.Session!.Prompt.Length);
        Assert.Null(change.Session.Metadata);
        // La instancia publicada no cambia aunque el Business siga mutando la suya.
        Assert.Equal(SessionStatus.Queued, change.Session.Status);
    }

    [Fact]
    public void PublishResync_ReachesEverySubscriber()
    {
        var feed = new AgentSessionChangeFeed();
        using var first = feed.Subscribe("owl");
        using var second = feed.Subscribe("otro");

        feed.PublishResync();

        Assert.True(first.Reader.TryRead(out var a) && a.IsResync);
        Assert.True(second.Reader.TryRead(out var b) && b.IsResync);
    }

    [Fact]
    public void FullQueue_DoesNotBlockAndFlagsOneOverflow()
    {
        var feed = new AgentSessionChangeFeed();
        using var subscription = feed.Subscribe("owl");

        for (var i = 0; i < AgentSessionChangeSubscription.Capacity + 5; i++)
            feed.Publish(Session($"s{i}", "owl", SessionStatus.Running), SessionStatus.Queued);

        Assert.True(subscription.TakeOverflow());
        Assert.False(subscription.TakeOverflow());
    }

    [Fact]
    public void Dispose_RemovesTheSubscription()
    {
        var feed = new AgentSessionChangeFeed();
        var subscription = feed.Subscribe("owl");
        Assert.Equal(1, feed.SubscriberCount);

        subscription.Dispose();
        feed.Publish(Session("s1", "owl", SessionStatus.Running), SessionStatus.Queued);

        Assert.Equal(0, feed.SubscriberCount);
        Assert.True(subscription.Reader.Completion.IsCompleted);
    }

    [Fact]
    public async Task EventsStream_WritesReadyThenCamelCaseSessionEvents()
    {
        var feed = new AgentSessionChangeFeed();
        var http = new DefaultHttpContext();
        var body = new SynchronizedBody();
        http.Response.Body = body;
        using var aborted = new CancellationTokenSource();

        var stream = AgentSessionEventsStream.WriteAsync(http, feed, new SingleUserAgentCallerContext(),
            new StubLifetime(), aborted.Token);
        await WaitUntilAsync(() => feed.SubscriberCount == 1);

        feed.Publish(Session("s1", SingleUserAgentCallerContext.DefaultOwner, SessionStatus.Running),
            SessionStatus.Queued);
        feed.PublishResync();
        await WaitUntilAsync(() => body.Text.Contains("event: resync", StringComparison.Ordinal));

        aborted.Cancel();
        await stream;

        var text = body.Text;
        Assert.Equal("text/event-stream", http.Response.ContentType);
        Assert.StartsWith("event: ready\n", text, StringComparison.Ordinal);
        Assert.Contains("event: session\ndata: {\"internalSessionId\":\"s1\"", text, StringComparison.Ordinal);
        Assert.Contains("\"status\":3", text, StringComparison.Ordinal);
        Assert.True(text.IndexOf("event: session", StringComparison.Ordinal) <
                    text.IndexOf("event: resync", StringComparison.Ordinal));
        Assert.Equal(0, feed.SubscriberCount);
    }

    private static AgentSessionData Session(string id, string owner, SessionStatus status) => new()
    {
        InternalSessionId = id,
        OwnerUserId = owner,
        MachineId = "m1",
        Provider = "claude",
        Prompt = "haz algo",
        Status = status,
        CreatedAt = DateTime.UtcNow
    };

    [Fact]
    public void Snapshot_CopiesTodoSummaryWithoutUpdatedAt()
    {
        var feed = new AgentSessionChangeFeed();
        using var subscription = feed.Subscribe("owl");
        var session = Session("s1", "owl", SessionStatus.Running);
        session.TodoSummary = new AgentTodoSummary
        {
            Version = 9,
            Total = 2,
            InProgress = 1,
            Completed = 1,
            ActiveText = new string('a', 90),
            UpdatedAt = DateTime.UtcNow
        };

        feed.Publish(session, SessionStatus.Idle);
        session.TodoSummary = null;

        Assert.True(subscription.Reader.TryRead(out var change));
        Assert.Equal(9, change!.Session!.TodoSummary!.Version);
        Assert.Equal(80, change.Session.TodoSummary.ActiveText!.Length);
        Assert.Null(change.Session.TodoSummary.UpdatedAt);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("La condicion no se cumplio a tiempo.");
            await Task.Delay(10);
        }
    }

    // El test lee el cuerpo mientras el stream escribe en otro hilo.
    private sealed class SynchronizedBody : MemoryStream
    {
        private readonly object _sync = new();

        public string Text
        {
            get { lock (_sync) return Encoding.UTF8.GetString(ToArray()); }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_sync) base.Write(buffer, offset, count);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_sync) base.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
