using System.Runtime.InteropServices;

namespace OwlAgents.Core.Infrastructure;

/// <summary>
/// El PC donde corre este proceso. Existe como interfaz por dos razones: los tests necesitan un
/// host determinista, y el arranque usa el nombre de maquina para elegir entre varias maquinas
/// registradas sin que nadie tenga que teclearlo.
/// </summary>
public interface IHostIdentity
{
    /// <summary>Nombre con el que el runtime local se registra en <c>owl.AgentMachine</c>.</summary>
    string MachineName { get; }

    string UserName { get; }

    string UserDomain { get; }

    string UserProfile { get; }

    string Os { get; }
}

/// <summary>
/// Identidad real del proceso. <c>OWLAGENTS_MACHINE_ID</c> sustituye al nombre de maquina, que hace
/// falta cuando el MCP no corre en la misma maquina que OwlAgents.Api y por tanto su
/// <c>Environment.MachineName</c> no coincide con ninguna fila registrada.
/// </summary>
public sealed class HostIdentity : IHostIdentity
{
    public const string MachineIdVariable = "OWLAGENTS_MACHINE_ID";

    public static readonly HostIdentity Current = new();

    public string MachineName { get; } = ReadOverride() ?? Environment.MachineName;

    public string UserName { get; } = Environment.UserName;

    public string UserDomain { get; } = Environment.UserDomainName;

    public string UserProfile { get; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public string Os { get; } = RuntimeInformation.OSDescription;

    private static string? ReadOverride()
    {
        var value = Environment.GetEnvironmentVariable(MachineIdVariable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
