using ModelContextProtocol;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>
/// MCP 2026-07-28 reports validation and business errors as tool results with
/// <c>isError: true</c>. The C# SDK only forwards the exception message when the type is
/// <see cref="McpException"/>; any other throw reaches the client as the opaque
/// "An error occurred invoking '&lt;tool&gt;'.", hiding rejected tickets, branches or worktrees.
/// </summary>
internal static class McpToolErrors
{
    public static async Task<T> InvokeAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception exception) when (IsRecoverable(exception))
        {
            throw new McpException(exception.Message, exception);
        }
    }

    internal static bool IsRecoverable(Exception exception) =>
        exception is ArgumentException
            or InvalidOperationException
            or FileNotFoundException
            or DirectoryNotFoundException
            or InvalidDataException
            or TimeoutException;
}
