using System.Collections.Concurrent;

namespace OwlAgents.Api.Agents;

// Mapa en memoria machineId <-> connectionId de SignalR. Singleton: refleja que bridges hay
// conectados ahora mismo (presencia). La verdad persistida vive en owl.AgentMachine.
public interface IAgentBridgeRegistry
{
    void Add(string machineId, string connectionId);
    void Remove(string connectionId);
    bool IsOnline(string machineId);
    string? GetConnectionId(string machineId);
    string? GetMachineId(string connectionId);
}

public sealed class AgentBridgeRegistry : IAgentBridgeRegistry
{
    private readonly ConcurrentDictionary<string, string> _connByMachine = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _machineByConn = new(StringComparer.Ordinal);

    public void Add(string machineId, string connectionId)
    {
        _connByMachine[machineId] = connectionId;
        _machineByConn[connectionId] = machineId;
    }

    public void Remove(string connectionId)
    {
        if (_machineByConn.TryRemove(connectionId, out var machineId))
        {
            // Solo quita el mapping si sigue apuntando a esta conexion (evita borrar un reconnect).
            _connByMachine.TryGetValue(machineId, out var current);
            if (current == connectionId) _connByMachine.TryRemove(machineId, out _);
        }
    }

    public bool IsOnline(string machineId) => _connByMachine.ContainsKey(machineId);
    public string? GetConnectionId(string machineId) => _connByMachine.TryGetValue(machineId, out var c) ? c : null;
    public string? GetMachineId(string connectionId) => _machineByConn.TryGetValue(connectionId, out var m) ? m : null;
}
