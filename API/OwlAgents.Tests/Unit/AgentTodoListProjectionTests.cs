using OwlAgents.Database.Datas.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class AgentTodoListProjectionTests
{
    [Fact]
    public void ReadTodoSummary_WithoutColumnsOrNullVersion_IsNull()
    {
        Assert.Null(AgentSessionDatabase.ReadTodoSummary(27, false, 1, 1, 0, 0, 1, "x", false));
        Assert.Null(AgentSessionDatabase.ReadTodoSummary(34, true, 0, 0, 0, 0, 0, null, false));
    }

    [Fact]
    public void ReadTodoSummary_CompactsActiveTextAndOmitsItWhenIdle()
    {
        var active = AgentSessionDatabase.ReadTodoSummary(34, false, 59, 2, 0, 1, 1, new string('a', 90), false);
        var idle = AgentSessionDatabase.ReadTodoSummary(34, false, 3, 1, 0, 0, 1, "no debe viajar", false);

        Assert.Equal(59, active!.Version);
        Assert.Equal(80, active.ActiveText!.Length);
        Assert.Null(active.UpdatedAt);
        Assert.Null(idle!.ActiveText);
    }

    [Fact]
    public void SelectSql_OmitsTheTodoTableWhenTheMigrationIsMissing()
    {
        var missing = AgentSessionDatabase.SelectSql(groups: true, summary: false, todos: false, " WHERE 1 = 1");
        var present = AgentSessionDatabase.SelectSql(groups: false, summary: true, todos: true, " WHERE OwnerUserId = @owner");

        Assert.Contains("CAST(NULL AS BIGINT) AS TodoVersion", missing, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentSessionTodo", missing, StringComparison.Ordinal);
        Assert.Contains("OUTER APPLY", present, StringComparison.Ordinal);
        Assert.Contains("owl.AgentSessionTodo", present, StringComparison.Ordinal);
        Assert.DoesNotContain("SnapshotJson", present, StringComparison.Ordinal);
    }
}
