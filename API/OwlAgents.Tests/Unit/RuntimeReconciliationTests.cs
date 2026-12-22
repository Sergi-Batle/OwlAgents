using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.Services.Codex;
using OwlAgents.Core.Services.Pi;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class RuntimeReconciliationTests
{
    [Fact]
    public async Task PiSnapshotDoesNotReportIdleWhileThePromptIsBeingDispatched()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = new PiRpcSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()), NullLogger<PiRpcSessionManager>.Instance);
        var session = new PiRpcSessionManager.PiSession("dispatching", "test-dir", ".");
        var process = StartWaitingProcess(); // owned and disposed by the manager
        session.Attach(process);
        var sessions = (ConcurrentDictionary<string, PiRpcSessionManager.PiSession>)
            typeof(PiRpcSessionManager).GetField("_sessions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        sessions[session.InternalSessionId] = session;

        await session.Gate.WaitAsync();
        Assert.Equal("running", Assert.Single(manager.SnapshotActiveSessions()).Status);
        session.BeginTurn();
        session.Gate.Release();
        Assert.Equal("running", Assert.Single(manager.SnapshotActiveSessions()).Status);
        session.EndTurn();
        Assert.Equal("idle", Assert.Single(manager.SnapshotActiveSessions()).Status);
    }

    [Fact]
    public async Task CodexOverloadRejectsNewTurnsAndPreservesActiveTurnsAndSteering()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = new CodexAppServerSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions { CodexMaxDescendantProcesses = 128 }),
            NullLogger<CodexAppServerSessionManager>.Instance);
        var process = StartWaitingProcess(); // owned and disposed by the manager
        typeof(CodexAppServerSessionManager).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(manager, process);
        var turns = (ConcurrentDictionary<string, string>)typeof(CodexAppServerSessionManager)
            .GetField("_activeThreadTurns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        turns["thread-one"] = "turn-one";
        manager.ProcessHealthInspector = p => new(p.Id, 140, 200, 500, 1_000_000);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => manager.CheckProcessHealthAsync(false, default));
        Assert.Contains("process limit reached", error.Message);
        Assert.False(process.HasExited);
        Assert.Equal("turn-one", turns["thread-one"]);
        await manager.CheckProcessHealthAsync(true, default);
        Assert.False(process.HasExited);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public async Task CodexIdleSweepReleasesOnlyAQuietHost(bool activeNativeTurn, bool pendingRequest, bool recentActivity)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = new CodexAppServerSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()), NullLogger<CodexAppServerSessionManager>.Instance);
        var process = StartWaitingProcess();
        var processId = process.Id;
        typeof(CodexAppServerSessionManager).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, process);
        manager.LastActivityUtc = recentActivity ? DateTime.UtcNow : DateTime.UtcNow.AddHours(-1);
        var turns = (ConcurrentDictionary<string, string>)typeof(CodexAppServerSessionManager)
            .GetField("_activeThreadTurns", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        if (activeNativeTurn) turns["native-thread"] = "active-turn";
        var requests = (ConcurrentDictionary<long, TaskCompletionSource<System.Text.Json.JsonElement>>)
            typeof(CodexAppServerSessionManager).GetField("_pending", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manager)!;
        if (pendingRequest) requests[1] = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.True(manager.Capabilities.SupportsIdleSweep);
        await manager.SweepIdleAsync(TimeSpan.FromMinutes(30));

        if (activeNativeTurn || pendingRequest || recentActivity)
            Assert.False(process.HasExited);
        else
        {
            Assert.Null(typeof(CodexAppServerSessionManager).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manager));
            // El handle original ya se ha cerrado; consultar otro comprueba la salida del proceso real.
            try
            {
                using var remaining = Process.GetProcessById(processId);
                Assert.True(remaining.WaitForExit(5000));
            }
            catch (ArgumentException) { /* El proceso ya desaparecio. */ }
        }
    }

    [Fact]
    public void PiRecoveryDoesNotConsumeTheSuccessfulTurnsSettlement()
    {
        var session = new PiRpcSessionManager.PiSession("recover", "test-dir", ".");
        session.BeginTurn();
        session.RecordProviderError("fetch failed");
        session.BeginRetry();
        session.BeginTurn();
        Assert.True(session.TurnActive);
        Assert.False(session.TurnDone.Task.IsCompleted);
        session.RecordAssistantSuccess();
        session.EndRetry(true, null);
        Assert.Null(session.PendingProviderError);
        session.EndTurn();
        Assert.False(session.TurnActive);
        Assert.True(session.TurnDone.Task.IsCompleted);
    }

    [Fact]
    public async Task CodexIdleSweepAlsoTerminatesItsChildProcesses()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var services = new ServiceCollection().BuildServiceProvider();
        await using var manager = new CodexAppServerSessionManager(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new AgentRuntimeOptions()), NullLogger<CodexAppServerSessionManager>.Instance);
        var process = Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = """-NoProfile -Command "$child = Start-Process powershell.exe -ArgumentList '-NoProfile','-Command','[Threading.Thread]::Sleep(60000)' -PassThru -WindowStyle Hidden; Write-Output $child.Id; [Console]::In.ReadLine() | Out-Null""",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        })!;
        typeof(CodexAppServerSessionManager).GetField("_process", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(manager, process);
        var childId = int.Parse((await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!);
        using var child = Process.GetProcessById(childId);
        try
        {
            Assert.False(child.HasExited);
            manager.LastActivityUtc = DateTime.UtcNow.AddHours(-1);
            await manager.SweepIdleAsync(TimeSpan.FromMinutes(30));
            Assert.True(child.WaitForExit(5000));
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public void PiExhaustedRetriesWaitForSettlementAndTheNextTurnCanFinish()
    {
        var session = new PiRpcSessionManager.PiSession("recover", "test-dir", ".");
        session.BeginTurn();
        session.RecordProviderError("fetch failed");
        session.BeginRetry();
        session.EndRetry(false, "retry exhausted");
        Assert.True(session.TurnActive);
        Assert.False(session.TurnDone.Task.IsCompleted);
        Assert.Equal("retry exhausted", session.PendingProviderError);
        session.EndTurn();
        Assert.True(session.TurnDone.Task.IsCompleted);
        session.BeginTurn();
        Assert.Null(session.PendingProviderError);
        session.EndTurn();
        Assert.True(session.TurnDone.Task.IsCompleted);
    }

    private static Process StartWaitingProcess() => Process.Start(new ProcessStartInfo
    {
        FileName = "cmd.exe",
        Arguments = "/c set /p OWL_AUDIT_TEST_WAIT=",
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true
    })!;
}
