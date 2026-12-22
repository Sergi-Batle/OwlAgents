using System.Text.Json;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;
using OwlAgents.Core.Services;

namespace OwlAgents.Mcp.Infrastructure;

/// <summary>Separate OwlAgents installations reached by the local stdio MCP.</summary>
public sealed class AgentMachineRoutes : IDisposable
{
    private const string FileVariable = "OWLAGENTS_MCP_PEERS_FILE";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false
    };
    private readonly Dictionary<string, Peer> _peers = new(StringComparer.OrdinalIgnoreCase);

    private AgentMachineRoutes()
    {
    }

    internal static AgentMachineRoutes FromEnvironment(OwlOptions options, IHostIdentity host)
    {
        var configuredFile = Environment.GetEnvironmentVariable(FileVariable);
        var path = string.IsNullOrWhiteSpace(configuredFile)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "OwlAgents", "mcp-peers.json")
            : configuredFile;
        return Load(path, options, host, optional: string.IsNullOrWhiteSpace(configuredFile));
    }

    internal static AgentMachineRoutes Load(string path, OwlOptions options, IHostIdentity host, bool optional = false)
    {
        var routes = new AgentMachineRoutes();
        if (optional && !File.Exists(path)) return routes;

        try
        {
            var entries = JsonSerializer.Deserialize<Dictionary<string, PeerConfig?>>(File.ReadAllText(path), JsonOptions)
                ?? throw new InvalidDataException("Expected a JSON object keyed by machineId.");
            var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
            foreach (var (machineId, entry) in entries)
            {
                if (string.IsNullOrWhiteSpace(machineId) || machineId != machineId.Trim() ||
                    string.Equals(machineId, host.MachineName, StringComparison.OrdinalIgnoreCase) ||
                    routes._peers.ContainsKey(machineId))
                    throw new InvalidDataException("Peer machineIds must be distinct and different from the local machineId.");

                if (entry is null || !Uri.TryCreate(entry.ApiUrl, UriKind.Absolute, out var uri) ||
                    uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
                    uri.Query.Length > 0 || uri.Fragment.Length > 0 || string.IsNullOrWhiteSpace(entry.ApiKeyFile))
                    throw new InvalidDataException($"Peer '{machineId}' requires an HTTP(S) apiUrl and an apiKeyFile.");

                var key = File.ReadAllText(Path.GetFullPath(entry.ApiKeyFile, directory)).Trim();
                if (key.Length == 0) throw new InvalidDataException($"The API key for peer '{machineId}' is empty.");

                var peerOptions = options with
                {
                    ApiBaseUrl = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/"),
                    ApiKey = key
                };
                var client = new OwlApiClient(peerOptions);
                routes._peers.Add(machineId, new Peer(machineId, client, new OwlAgentService(peerOptions, client, host),
                    new OwlWaitService(client)));
            }
            return routes;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or InvalidDataException)
        {
            routes.Dispose();
            throw new InvalidOperationException($"Cannot load OwlAgents peers from '{path}'. {exception.Message}", exception);
        }
    }

    internal Peer? Find(string? machineId) =>
        machineId is null ? null : _peers.GetValueOrDefault(machineId.Trim());

    internal async Task<AgentMachinesResult> ListAsync(OwlAgentService primary, CancellationToken ct)
    {
        var local = await primary.GetMachinesAsync(ct);
        if (_peers.Count == 0) return local;

        var peers = await Task.WhenAll(_peers.Values.Select(async peer =>
            (peer.MachineId, Machine: await ReadMachineAsync(peer, ct))));
        var machines = local.Machines.Where(machine => !_peers.ContainsKey(machine.MachineId))
            .Concat(peers.Select(peer => peer.Machine).OfType<MachineData>()).ToArray();
        var unavailable = peers.Where(peer => peer.Machine is null).Select(peer => peer.MachineId).ToArray();
        return local with { Machines = machines, Count = machines.Length, UnavailablePeers = unavailable };
    }

    private static async Task<MachineData?> ReadMachineAsync(Peer peer, CancellationToken ct)
    {
        try
        {
            var result = await peer.Agents.GetMachinesAsync(ct);
            return result.Machines.FirstOrDefault(machine =>
                string.Equals(machine.MachineId, peer.MachineId, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (McpToolErrors.IsRecoverable(exception) || exception is JsonException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        foreach (var peer in _peers.Values) peer.Client.Dispose();
    }

    private sealed record PeerConfig(string? ApiUrl, string? ApiKeyFile);
    internal sealed record Peer(string MachineId, OwlApiClient Client, OwlAgentService Agents, OwlWaitService Waits);
}
