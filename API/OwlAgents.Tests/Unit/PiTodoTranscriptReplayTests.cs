using OwlAgents.Core.Services.Agents.Todos;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiTodoTranscriptReplayTests
{
    [Fact]
    public void Replay_CustomEntryOnActiveBranchBeatsInactiveToolResult()
    {
        var lines = File.ReadAllLines(Fixture("anon-branch.jsonl"));

        var hit = PiTodoTranscriptReplay.Replay(lines);

        Assert.NotNull(hit);
        Assert.Equal("custom", hit.SourceKind);
        Assert.Equal("in_progress", hit.Snapshot.Items[0].Status);
        Assert.Equal("Tarea anonimizada", hit.Snapshot.Items[0].Subject);
        Assert.Equal("revisando", hit.Snapshot.Items[0].ActiveForm);
        Assert.Equal(-4, hit.Snapshot.Version);
        Assert.DoesNotContain(hit.Snapshot.Items, item => item.Subject == "Rama inactiva");
    }

    [Fact]
    public void Replay_WithoutCustomEntry_UsesLastToolResultOnTheBranch()
    {
        var lines = new[]
        {
            """{"type":"session","version":3,"id":"root"}""",
            """{"type":"message","id":"a","parentId":"root","message":{"role":"toolResult","toolName":"todo","details":{"action":"create","params":{},"tasks":[{"id":1,"subject":"Primera","status":"pending"}],"nextId":2}}}""",
            """{"type":"message","id":"b","parentId":"a","message":{"role":"toolResult","toolName":"todo","details":{"action":"update","params":{},"tasks":[{"id":1,"subject":"Primera","status":"completed"}],"nextId":2}}}""",
            "{rota",
            ""
        };

        var hit = PiTodoTranscriptReplay.Replay(lines);

        Assert.NotNull(hit);
        Assert.Equal("toolResult", hit.SourceKind);
        Assert.Equal("completed", hit.Snapshot.Items[0].Status);
        Assert.Equal(-3, hit.Snapshot.Version);
    }

    [Fact]
    public void Replay_IgnoresTodoWithoutTaskDetails()
    {
        var lines = new[]
        {
            """{"type":"session","id":"root"}""",
            """{"type":"message","id":"a","parentId":"root","message":{"role":"toolResult","toolName":"todo","details":{"error":"Validation failed"}}}"""
        };

        Assert.Null(PiTodoTranscriptReplay.Replay(lines));
    }

    [Fact]
    public void Locator_ReadsOnlyTheManagedSessionDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), "owl-todo-locator-" + Guid.NewGuid().ToString("N"));
        var native = Path.Combine(root, "native");
        var sessionDir = Path.Combine(root, "managed", "sess-1");
        Directory.CreateDirectory(sessionDir);
        Directory.CreateDirectory(native);
        var older = Path.Combine(sessionDir, "old.jsonl");
        var newer = Path.Combine(sessionDir, "new.jsonl");
        File.WriteAllText(older, "{}\n");
        File.WriteAllText(newer, "{}\n");
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 2, 1, 0, 0, 0, DateTimeKind.Utc));
        var outside = Path.Combine(root, "other", "secret.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(outside)!);
        File.WriteAllText(outside, "{}\n");

        try
        {
            var found = PiTodoJsonlLocator.Find(Path.Combine(root, "managed"), "sess-1", outside, native);
            var imported = PiTodoJsonlLocator.Find(Path.Combine(root, "managed"), "missing", "ext-9", native);
            File.WriteAllText(Path.Combine(native, "ext-9.jsonl"), "{}\n");
            var direct = PiTodoJsonlLocator.Find(Path.Combine(root, "managed"), "missing", "ext-9", native);

            Assert.Equal(Path.GetFullPath(newer), Path.GetFullPath(found!));
            Assert.Null(imported);
            Assert.EndsWith("ext-9.jsonl", direct);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string Fixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Pi", "RpivTodo", name);
}
