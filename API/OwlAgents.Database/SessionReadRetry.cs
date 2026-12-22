using OwlAgents.Database.Infrastructure;

namespace OwlAgents.Database;

// Retry the entire read, including materialization, so an interrupted reader never leaks
// a partial result. Transactions and mutations are deliberately outside this policy.
public static class SessionReadRetry
{
    public static Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
        => ExecuteAsync(read, ct, AgentDbErrors.IsDeadlock);

    internal static async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> read,
        CancellationToken ct, Func<Exception, bool> retryable)
    {
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await read(ct); }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested && retryable(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds((100 << attempt) + Random.Shared.Next(50)), ct);
            }
        }
    }
}
