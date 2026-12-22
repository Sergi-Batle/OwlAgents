using OwlAgents.Core.Services.Agents.Todos;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class PiRpivTodoExtractorTests
{
    [Theory]
    [InlineData("create")]
    [InlineData("update")]
    [InlineData("list")]
    [InlineData("get")]
    [InlineData("delete")]
    [InlineData("clear")]
    public void Extract_AcceptsEveryActionWhenDetailsAreValid(string action)
    {
        var json = Result(action, """[{"id":1,"subject":"Inspeccionar","activeForm":"inspeccionando","status":"pending","blockedBy":[2]}]""", 2);

        var snapshot = PiRpivTodoExtractor.Extract(json, new DateTime(2026, 10, 18, 0, 0, 0, DateTimeKind.Utc));

        Assert.NotNull(snapshot);
        Assert.Equal("1", snapshot.Items[0].Id);
        Assert.Equal("Inspeccionar", snapshot.Items[0].Subject);
        Assert.Equal("pending", snapshot.Items[0].Status);
        Assert.Equal(["2"], snapshot.Items[0].BlockedBy);
        Assert.Equal(1, snapshot.Summary!.Total);
        Assert.Equal(1, snapshot.Summary.Pending);
    }

    [Fact]
    public void Extract_KeepsErrorSnapshotWhenTasksDidNotChange()
    {
        var json = """
            {"content":[{"type":"text","text":"Error: illegal transition completed → in_progress"}],
             "details":{"action":"update","params":{},"tasks":[{"id":4,"subject":"Cerrada","status":"completed"}],"nextId":5,"error":"illegal transition completed → in_progress"}}
            """;

        var snapshot = PiRpivTodoExtractor.Extract(json);

        Assert.NotNull(snapshot);
        Assert.Equal("4", snapshot.Items[0].Id);
        Assert.Equal("completed", snapshot.Items[0].Status);
        Assert.Equal(1, snapshot.Summary!.Completed);
    }

    [Fact]
    public void Extract_IgnoresArgsAndMissingDetails()
    {
        Assert.False(PiRpivTodoExtractor.Matches("bash"));
        Assert.True(PiRpivTodoExtractor.Matches(" todo "));
        Assert.Null(PiRpivTodoExtractor.Extract("""{"action":"create","status":"in_progress"}"""));
        Assert.Null(PiRpivTodoExtractor.Extract("""{"content":[{"type":"text","text":"Validation failed for tool \"todo\""}]}"""));
        Assert.Null(PiRpivTodoExtractor.Extract("""{"details":{"tasks":[],"nextId":"no"}}"""));
        Assert.Null(PiRpivTodoExtractor.Extract("not-json"));
    }

    [Fact]
    public void Extract_InProgressUsesActiveFormAndHidesDeletedFromCounts()
    {
        var json = Result("update", """
            [{"id":1,"subject":"Una","status":"deleted"},
             {"id":2,"subject":"Dos","activeForm":"implementando CLI y checkpoint","status":"in_progress"}]
            """, 3);

        var snapshot = PiRpivTodoExtractor.Extract(json)!;

        Assert.Equal(1, snapshot.Summary!.Total);
        Assert.Equal(0, snapshot.Summary.Pending);
        Assert.Equal(1, snapshot.Summary.InProgress);
        Assert.Equal("implementando CLI y checkpoint", snapshot.Summary.ActiveText);
        Assert.Equal("in_progress", snapshot.Items[1].Status);
    }

    private static string Result(string action, string tasks, int nextId)
        => "{\"content\":[{\"type\":\"text\",\"text\":\"ok\"}],\"details\":{\"action\":\"" + action +
           "\",\"params\":{},\"tasks\":" + tasks + ",\"nextId\":" + nextId + "}}";
}
