using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

// La subruta de una sesion NUNCA puede salirse del workspace: es lo que impide que un cliente pida
// arrancar un agente en cualquier carpeta del host.
public sealed class AgentWorkspaceResolverTests
{
    private static string Native(string path) => OperatingSystem.IsWindows() ? path : path.Replace(@"C:\", "/").Replace('\\', '/');
    private static readonly string Root = Native(@"C:\work\worktrees");

    [Fact]
    public void Resolve_WithoutRelativePath_ReturnsRoot()
        => Assert.Equal(Root, AgentWorkspaceResolver.Resolve(Root, null));

    [Theory]
    [InlineData("TASK-749", @"C:\work\worktrees\TASK-749")]
    [InlineData(@"TASK-749\CommonCore", @"C:\work\worktrees\TASK-749\CommonCore")]
    [InlineData(@"TASK-749\..\TASK-750", @"C:\work\worktrees\TASK-750")]
    public void Resolve_InsideRoot_ReturnsFullPath(string relative, string expected)
        => Assert.Equal(Native(expected), AgentWorkspaceResolver.Resolve(Root, Native(relative)));

    [Theory]
    [InlineData(@"..\repos")]
    [InlineData(@"TASK-749\..\..\repos")]
    [InlineData(@"C:\Windows\System32")]
    [InlineData(@"\\servidor\share")]
    public void Resolve_OutsideRoot_ReturnsNull(string relative)
        => Assert.Null(AgentWorkspaceResolver.Resolve(Root, relative.StartsWith("..") || relative.StartsWith("TASK") ? Native(relative) : relative));

    [Fact]
    public void Resolve_SiblingWithSharedPrefix_IsRejected()
        => Assert.Null(AgentWorkspaceResolver.Resolve(Native(@"C:\work\work"), Native(@"..\worktrees")));

    [Fact]
    public void Resolve_WithoutRoot_ReturnsNull()
        => Assert.Null(AgentWorkspaceResolver.Resolve("", "TASK-749"));
}
