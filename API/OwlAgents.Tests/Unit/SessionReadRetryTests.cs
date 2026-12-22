using OwlAgents.Database;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class SessionReadRetryTests
{
    [Fact]
    public async Task RecoversReadAndDoesNotReturnPartialResults()
    {
        var attempts = 0;
        var result = await SessionReadRetry.ExecuteAsync(_ =>
        {
            var rows = new List<int> { ++attempts };
            if (attempts < 3) throw new InvalidOperationException("deadlock");
            return Task.FromResult(rows);
        }, default, ex => ex.Message == "deadlock");
        Assert.Equal(3, attempts);
        Assert.Equal([3], result);
    }

    [Fact]
    public async Task ExhaustionIsBoundedAndReturnsOriginalError()
    {
        var error = new InvalidOperationException("deadlock");
        var attempts = 0;
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SessionReadRetry.ExecuteAsync<int>(_ => { attempts++; throw error; }, default, _ => true));
        Assert.Same(error, thrown);
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task NonTransientErrorsAreNeverRetried()
    {
        var attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => SessionReadRetry.ExecuteAsync<int>(
            _ => { attempts++; throw new InvalidOperationException(); }, default));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task CancellationInterruptsBackoff()
    {
        using var cancellation = new CancellationTokenSource();
        var attempts = 0;
        var retry = SessionReadRetry.ExecuteAsync<int>(_ =>
        {
            attempts++;
            throw new InvalidOperationException("deadlock");
        }, cancellation.Token, _ => true);
        cancellation.Cancel(); // The first attempt has already entered its asynchronous backoff.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retry);
        Assert.Equal(1, attempts);
    }
}
