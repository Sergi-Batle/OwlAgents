using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OwlAgents.Api.Agents;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Tests.Fakes;
using Xunit;

namespace OwlAgents.Tests.Unit;

public sealed class NativeSessionSecurityTests
{
    [Theory]
    [InlineData(true, "macos-local", "owl", "127.0.0.1", true)]
    [InlineData(true, "macos-local", "owl", "::1", true)]
    [InlineData(false, "macos-local", "owl", "127.0.0.1", false)]
    [InlineData(true, "cloud", "owl", "127.0.0.1", false)]
    [InlineData(true, "macos-local", "other", "127.0.0.1", false)]
    [InlineData(true, "macos-local", "owl", "192.0.2.1", false)]
    [InlineData(true, "macos-local", "owl", null, false)]
    public void TrustRequiresLocalProfileKnownClientOwnerAndSocketPeer(bool localOnly, string client, string owner, string? peer, bool allowed)
    {
        var options = new AgentRuntimeOptions { LocalOnly = localOnly };
        var context = new DefaultHttpContext();
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(AgentApiKeyHandler.ClientIdClaim, client), new Claim(AgentApiKeyHandler.OwnerClaim, owner)
        ], AgentApiKeyHandler.SchemeName));
        context.Connection.RemoteIpAddress = peer is null ? null : IPAddress.Parse(peer);
        context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        context.Request.Host = new HostString("localhost");
        var caller = new HttpAgentCallerContext(new HttpContextAccessor { HttpContext = context }, Options.Create(options));
        Assert.Equal(allowed, caller.IsTrustedLocalClient);
        Assert.Equal(allowed, AgentNativeSessionAccess.IsAllowed(caller, options));
    }

    [Theory]
    [InlineData(false, true, "owl")]
    [InlineData(true, false, "owl")]
    [InlineData(true, true, "other")]
    public async Task DisallowedCallerCannotListOrImportAndDoesNotInvokeDbOrManager(bool localOnly, bool trusted, string owner)
    {
        var manager = NativeCodexManager.Create();
        var db = Database();
        var business = Business(db, manager, new Caller(owner, true, trusted), localOnly);
        Assert.Empty((await business.GetNativeSessionsAsync(null, 10)).Sessions);
        await Assert.ThrowsAsync<AgentException>(() => business.ImportSessionAsync(new ImportAgentSessionRq
        { Provider = "codex", ExternalSessionId = "unregistered" }));
        Assert.Empty(((NativeCodexManager)manager).Calls);
        Assert.Equal(0, db.OpenCount);
    }

    [Fact]
    public async Task TrustedBearerListsAndImportsAsOwlButCannotAdoptOtherOwnersThread()
    {
        var manager = NativeCodexManager.Create();
        var db = Database();
        var business = Business(db, manager, new Caller("owl", true, true), true);
        var list = await business.GetNativeSessionsAsync("codex", 10);
        Assert.Equal(new[] { "own", "unregistered" }, list.Sessions.Select(s => s.ExternalSessionId));
        var result = await business.ImportSessionAsync(new ImportAgentSessionRq
        { Provider = "codex", ExternalSessionId = "unregistered", Repo = "/offline" });
        Assert.True(result.Created);
        Assert.Equal("owl", result.Session.OwnerUserId);
        var insert = Assert.Single(db.Commands, c => c.CommandText.Contains("INSERT INTO owl.AgentSession"));
        Assert.Equal("owl", insert.Value("@owner"));
        ((NativeCodexManager)manager).Calls.Clear();
        var denied = await Assert.ThrowsAsync<AgentException>(() => business.ImportSessionAsync(new ImportAgentSessionRq
        { Provider = "codex", ExternalSessionId = "foreign" }));
        Assert.Equal(AgentErrorCodes.SessionNotFound, denied.Code);
        Assert.Empty(((NativeCodexManager)manager).Calls);
    }

    [Fact]
    public void AnonymousLocalOnlyIsNotTrustedButSqlServerHistoricalModeIsPreserved()
    {
        var caller = new SingleUserAgentCallerContext();
        Assert.False(AgentNativeSessionAccess.IsAllowed(caller, new AgentRuntimeOptions { LocalOnly = true }));
        Assert.True(AgentNativeSessionAccess.IsAllowed(caller, new AgentRuntimeOptions()));
    }

    [Fact]
    public async Task ListingResolvesOneBatchPreservingDuplicatesAndGlobalImportedState()
    {
        var manager = NativeCodexManager.Create();
        ((NativeCodexManager)manager).ThreadIds = Enumerable.Range(0, 98).Select(i => $"id-{i}")
            .Concat(["own", "own"]).ToArray();
        var db = Database();
        var list = await Business(db, manager, new Caller("owl", true, true), true)
            .GetNativeSessionsAsync("codex", 100);
        Assert.Equal(100, list.Sessions.Count);
        Assert.Equal(new[] { "own", "own" }, list.Sessions.TakeLast(2).Select(s => s.ExternalSessionId));
        Assert.All(list.Sessions.TakeLast(2), s => Assert.True(s.Imported));
        Assert.False(list.Sessions[0].Imported);
        var command = Assert.Single(db.Commands);
        Assert.Contains("s.Provider = @provider", command.CommandText);
        Assert.Contains("s.OwnerUserId <> @owner", command.CommandText);
        Assert.Equal(102, command.Parameters.Count);
    }

    [Fact]
    public async Task EmptyNativeListDoesNotOpenDatabase()
    {
        var manager = NativeCodexManager.Create();
        ((NativeCodexManager)manager).ThreadIds = [];
        var db = Database();
        Assert.Empty((await Business(db, manager, new Caller("owl", true, true), true)
            .GetNativeSessionsAsync(null, 10)).Sessions);
        Assert.Equal(0, db.OpenCount);
    }

    internal static RecordingAgentDb Database() => new()
    {
        Scalar = command => Task.FromResult<object?>(command.CommandText.Contains("OBJECT_ID")
            ? 1 : command.CommandText.Contains("COUNT(*)")
            ? command.Value("@external") as string == "foreign" ? 1 : 0
            : null),
        Reader = command => command.CommandText.Contains("AS requested(idx, externalId)")
            ? RecordingAgentDb.Rows(["idx", "foreign", "imported"], Enumerable.Range(0, command.Parameters.Count - 2)
                .Select(i => new object[] { i, (string)command.Value($"@id{i}")! == "foreign" ? 1 : 0,
                    (string)command.Value($"@id{i}")! == "own" ? 1 : 0 }).ToArray())
            : RecordingAgentDb.Rows([])
    };

    private static AgentSessionBusiness Business(RecordingAgentDb db, OwlAgents.Core.Services.Codex.ICodexAppServerSessionManager manager,
        IAgentCallerContext caller, bool localOnly) => new(db, new MachineDatabase(), new AgentSessionDatabase(),
        new AgentSessionAuxDatabase(), new AgentWorkspaceDatabase(), new AgentApiClientDatabase(), new LookupDatabase(),
        null!, new FakeLocalAgentRuntime("macos-local"), new AgentProviderRegistry([manager]), caller, [],
        Options.Create(new AgentRuntimeOptions { LocalOnly = localOnly }), NullLogger<AgentSessionBusiness>.Instance);

    private sealed record Caller(string OwnerUserId, bool IsAuthenticated, bool IsTrustedLocalClient) : IAgentCallerContext
    { public string? ClientId => IsAuthenticated ? "test" : null; }
}
