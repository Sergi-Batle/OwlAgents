using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.Database.Datas.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class AgentSessionTodoDatabaseTests
{
    [Theory]
    [InlineData(null, 0, 1, true)]
    [InlineData("none", 0, 1, true)]
    [InlineData("live", 4, 5, true)]
    [InlineData("live", 9, 9, false)]
    [InlineData("output", 12, 11, false)]
    public void ShouldReplace_IsMonotonicUnlessMarker(string? source, long current, long incoming, bool expected)
        => Assert.Equal(expected, AgentSessionTodoDatabase.ShouldReplace(source, current, incoming));

    [Fact]
    public void CanWrite_RejectsUnknownSourceAndEmptyIdentity()
    {
        Assert.True(AgentSessionTodoDatabase.CanWrite("s1", "pi", "live"));
        Assert.False(AgentSessionTodoDatabase.CanWrite("", "pi", "live"));
        Assert.False(AgentSessionTodoDatabase.CanWrite("s1", "pi", "widget"));
    }

    [Fact]
    public void Counts_HideDeletedAndKeepFirstActiveForm()
    {
        var counts = AgentSessionTodoDatabase.Counts(
        [
            new AgentTodoItem { Id = "1", Subject = "Borrada", Status = "deleted" },
            new AgentTodoItem { Id = "2", Subject = "Dos", ActiveForm = "implementando", Status = "in_progress" },
            new AgentTodoItem { Id = "3", Subject = "Hecha", Status = "completed" }
        ]);

        Assert.Equal((2, 0, 1, 1, "implementando"), counts);
    }

    [Fact]
    public void SnapshotJson_RoundTripsItemsAndNoneHasNoSnapshot()
    {
        var json = AgentSessionTodoDatabase.SerializeItems(
        [
            new AgentTodoItem { Id = "1", Subject = "Inspeccionar", Status = "pending" }
        ]);
        var items = AgentSessionTodoDatabase.DeserializeItems(json);
        Assert.Equal("1", items[0].Id);
        Assert.Equal("pending", items[0].Status);

        var row = new AgentSessionTodoRow { Source = "none", Version = 0, SnapshotJson = null };
        Assert.Null(row.ToSnapshot());
        Assert.Contains("OR target.Source = N'none'", AgentSessionTodoDatabase.ReplacePredicate, StringComparison.Ordinal);
    }
}
