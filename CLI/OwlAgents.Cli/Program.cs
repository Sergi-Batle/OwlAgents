using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Services;

namespace OwlAgents.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        OwlCommand command;
        try
        {
            command = OwlCommandLine.Parse(args);
        }
        catch (ArgumentException exception)
        {
            // El uso completo solo se imprime cuando la linea de comandos no se entiende: en el camino
            // bueno la salida es la del comando y nada mas.
            await Console.Error.WriteLineAsync(exception.Message);
            await Console.Error.WriteLineAsync();
            await Console.Error.WriteLineAsync(OwlCommandLine.Usage);
            return 2;
        }

        // Local audit/help must not initialize API options, clients or the profile catalogue.
        if (command is AuditCommand audit) return await AuditCliRunner.RunConsoleAsync(audit);
        if (command is HelpCommand) { await Console.Out.WriteLineAsync(OwlCommandLine.Usage); return 0; }

        OwlOptions options;
        try
        {
            options = OwlOptions.FromEnvironment();
        }
        catch (InvalidOperationException exception)
        {
            // Configuracion de entorno invalida (OWLAGENTS_API_URL, timeouts): es un fallo de arranque, no
            // de la operacion, y no tiene sentido volcar el uso completo detras.
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }

        using var api = new OwlApiClient(options);
        var runner = new OwlCliRunner(
            new OwlAgentService(options, api),
            new McpProfileService(McpProfileOptions.FromEnvironment()),
            options,
            Console.Out,
            Console.Error,
            Console.In);

        // Ctrl+C en una espera larga no debe dejar el proceso a medias: se cancela el comando y el
        // agente sigue vivo en la API, que es lo que se espera de un cliente.
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        try
        {
            return await runner.RunAsync(command, cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            await Console.Error.WriteLineAsync("Cancelado. La sesion sigue viva en OwlAgents.Api.");
            return 1;
        }
    }
}
