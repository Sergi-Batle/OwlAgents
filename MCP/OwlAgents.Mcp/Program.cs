using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using ModelContextProtocol.Protocol;
using OwlAgents.Core.Configuration;
using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Services;
using OwlAgents.Mcp.Infrastructure;
using OwlAgents.Mcp.Mcp;
using System.Text.Json;
using System.Text.Json.Serialization;
using OwlAgents.Core.Audit;
using OwlAgents.Mcp.Cloud;

namespace OwlAgents.Mcp;

public static class Program
{
    // El SDK usa estas opciones para inferir el outputSchema. No se añade aqui el converter UTC:
    // un converter custom vuelve opaco DateTime para el exportador y perderia format=date-time.
    internal static JsonSerializerOptions ToolJsonOptions { get; } = new(McpJsonUtilities.DefaultOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // La serializacion del structuredContent sí normaliza los DATETIME2 UTC sin Kind que llegan
    // del backend. El schema sigue derivandose con ToolJsonOptions y conserva format=date-time.
    internal static JsonSerializerOptions StructuredOutputJsonOptions { get; } = CreateStructuredOutputJsonOptions();

    private static JsonSerializerOptions CreateStructuredOutputJsonOptions()
    {
        var options = new JsonSerializerOptions(ToolJsonOptions);
        options.Converters.Add(new UtcDateTimeJsonConverter());
        return options;
    }

    public static async Task Main(string[] args)
    {

        _ = HostVersion.StartedAt;
        var transport = CloudOptions.Transport(Environment.GetEnvironmentVariable("OWLAGENTS_MCP_TRANSPORT"));
        if (transport == "http")
        {
            var backend = OwlOptions.FromEnvironment();
            var cloud = CloudOptions.FromEnvironment(backend);
            await using var app = CloudHttpServer.Build(cloud, backend);
            await app.RunAsync();
            return;
        }

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings { Args = args });

        builder.Logging.ClearProviders();
        builder.Logging.AddConsole(options =>
        {
            options.LogToStandardErrorThreshold = LogLevel.Trace;
            // Default QueueFullMode.Wait blocks the request thread when stderr is not drained.
            // Drop only after the queue is full; normal handshake logs are unchanged.
            options.QueueFullMode = ConsoleLoggerQueueFullMode.DropWrite;
        });

        var options = OwlOptions.FromEnvironment();
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<IOwlApiClient, OwlApiClient>();
        // El host local decide la maquina cuando hay varias registradas y no se pasa machineId.
        builder.Services.AddSingleton<IHostIdentity>(HostIdentity.Current);
        builder.Services.AddSingleton(sp =>
            AgentMachineRoutes.FromEnvironment(options, sp.GetRequiredService<IHostIdentity>()));
        builder.Services.AddSingleton<OwlAgentService>();
        builder.Services.AddSingleton<OwlWaitService>();

        // Los perfiles MCP no pasan por la API: son ficheros de configuracion de esta maquina.
        builder.Services.AddSingleton(McpProfileOptions.FromEnvironment());
        builder.Services.AddSingleton<McpProfileService>();

        builder.Services.AddSingleton(AuditOptions.FromEnvironment());
        builder.Services.AddSingleton<AuditService>();

        var handshake = new StdioHandshakeGate();
        builder.Services.AddSingleton(handshake);
        builder.Services.AddHostedService(sp => sp.GetRequiredService<StdioHandshakeGate>());
        builder.Services
            .AddMcpServer(ConfigureServerInfo)
            .WithStdioServerTransport()
            .WithTools<OwlTools>(ToolJsonOptions)
            .WithMessageFilters(handshake.Register);

        // Se corre despues de WithTools para quedarse con las tools ya descubiertas y volver a
        // publicarlas en el orden fijo de OwlToolOrder.
        OrderTools(builder.Services);

        await builder.Build().RunAsync();
    }

    internal static void ConfigureServerInfo(McpServerOptions options) => options.ServerInfo = new Implementation
    { Name = "OwlAgents.Mcp", Version = HostVersion.Version };

    internal static void OrderTools(IServiceCollection services, Func<McpServerTool, bool>? include = null)
    {
        services.Configure<McpServerOptions>(options =>
        {
            if (options.ToolCollection is not { } discovered)
            {
                return;
            }

            var ordered = new OrderedToolCollection();
            foreach (var tool in discovered)
            {
                if (include is null || include(tool)) ordered.Add(tool);
            }

            options.ToolCollection = ordered;
        });
    }
}
