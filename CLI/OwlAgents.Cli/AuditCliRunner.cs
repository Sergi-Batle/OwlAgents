using System.Text.Json;
using OwlAgents.Core.Audit;

namespace OwlAgents.Cli;

public sealed class AuditCliRunner(AuditService service, TextWriter output, TextWriter error)
{
    public async Task<int> RunAsync(AuditCommand command, CancellationToken cancellationToken = default)
    {
        try
        {
            var f = command.Filter;
            switch (command.Operation)
            {
                case "sessions":
                    var sessions = await service.SessionsAsync(f, cancellationToken);
                    Write(command, sessions, AuditSummary.Describe(sessions)); break;
                case "show":
                    var session = await service.SessionAsync(f.Session!, f.Limit, f.Offset, cancellationToken);
                    Write(command, session, AuditSummary.Describe(session)); break;
                case "search":
                    var search = await service.SearchAsync(f, cancellationToken);
                    Write(command, search, AuditSummary.Describe(search)); break;
                case "stats":
                    var stats = await service.StatsAsync(f, cancellationToken);
                    Write(command, stats, AuditSummary.Describe(stats)); break;
                default: throw new ArgumentException("Unknown audit operation.");
            }
            return 0;
        }
        catch (OperationCanceledException) { throw; }
        catch (ArgumentException ex) { await error.WriteLineAsync(ex.Message); return 2; }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        { await error.WriteLineAsync(ex.Message); return 1; }
    }

    private void Write<T>(AuditCommand command, T result, string summary) =>
        output.WriteLine(command.Json ? JsonSerializer.Serialize(result, OwlCliRunner.JsonOptions) : summary);

    internal static async Task<int> RunConsoleAsync(AuditCommand command)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            return await new AuditCliRunner(new AuditService(AuditOptions.FromEnvironment()), Console.Out, Console.Error)
                .RunAsync(command, cancellation.Token);
        }
        catch (OperationCanceledException) { await Console.Error.WriteLineAsync("Auditoria cancelada."); return 1; }
        finally { Console.CancelKeyPress -= handler; }
    }
}
