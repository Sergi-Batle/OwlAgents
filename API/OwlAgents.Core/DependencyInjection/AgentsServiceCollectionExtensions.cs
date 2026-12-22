using System.Data.Common;
using OwlAgents.Database.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using OwlAgents.Core.Business.Agent;
using OwlAgents.Core.Business.Agents;
using OwlAgents.Core.Business.Cache;
using OwlAgents.Core.Business.Prompt;
using OwlAgents.Core.Services.AgentRuntime;
using OwlAgents.Core.Services.Agents;
using OwlAgents.Core.Services.Claude;
using OwlAgents.Core.Services.Codex;
using OwlAgents.Core.Services.Grok;
using OwlAgents.Core.Services.Pi;
using OwlAgents.Core.Services.Webhooks;
using OwlAgents.Database.Datas.Agent;
using OwlAgents.Database.Datas.Agents;
using OwlAgents.Database.Datas.Cache;
using OwlAgents.Database.Datas.Lookup;
using OwlAgents.Database.Datas.Prompt;

namespace OwlAgents.Core.DependencyInjection;

// Punto de entrada del servidor de agentes. Un host que quiera sesiones de agente registra esto y ya
// tiene el motor completo:
//
//   services.AddOwlAgents();                       // motor + proveedores + catalogo + prompts
//   app.MapAgentSessionEndpoints();                // superficie HTTP (OwlAgents.Api)
//
// Aqui no hay ticket tracking, branches or notifications: eso es the issue tracker, que llama a este servidor por HTTP.
// Lo que el host quiera enganchar al ciclo de vida entra por IAgentSessionObserver; quien llama, por
// IAgentCallerContext.
public static class AgentsServiceCollectionExtensions
{
    public static IServiceCollection AddOwlAgents(this IServiceCollection services)
    {
        // Conexion a OwlAgents (compartida con the issue tracker, pero cada lado solo toca sus tablas).
        services.AddSingleton<IAgentDbConnectionFactory, AgentDbConnectionFactory>();

        // Datos del servidor (schema owl, tablas de agentes/prompts).
        services.AddScoped<MachineDatabase>();
        services.AddScoped<AgentSessionDatabase>();
        services.AddScoped<AgentSessionTodoDatabase>();
        services.AddScoped<AgentSessionAuxDatabase>();
        services.AddScoped<AgentWorkspaceDatabase>();
        services.AddScoped<AgentApiClientDatabase>();
        services.AddScoped<AgentWebhookDatabase>();
        services.AddScoped<AgentConfigDatabase>();
        services.AddScoped<AgentSessionConfigDatabase>();
        services.AddScoped<BotDatabase>();
        services.AddScoped<PromptDatabase>();
        services.AddScoped<LookupDatabase>();
        services.AddScoped<AgentsCacheDatabase>();
        services.AddScoped<AgentWaitDatabase>();
        services.AddScoped<AgentsGroupDatabase>();

        // Grupos y mensajes entre agentes (mig. 118). Credenciales y limitador son singletons: el
        // secreto HMAC y la ventana de ritmo por remitente valen para todo el proceso.
        services.AddSingleton(sp => new AgentSessionCredentials(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<OwlAgents.BaseTypes.Options.AgentRuntimeOptions>>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<AgentSessionCredentials>>()));
        services.AddSingleton<AgentMessageRateLimiter>();
        services.AddScoped<AgentsGroupBusiness>();

        services.AddScoped<AgentSessionBusiness>();
        services.AddScoped<AgentSessionOutputReader>();
        // Esperas durables (mig. 117): observan turnos, nunca los arrancan ni los paran. El worker que
        // las evalua sin clientes conectados lo registra el host (AgentWaitCoordinatorWorker).
        services.AddScoped<AgentWaitCoordinator>();
        services.AddScoped<AgentWaitBusiness>();
        services.AddScoped<AgentConfigBusiness>();
        services.AddScoped<AgentSessionConfigBusiness>();
        services.AddScoped<BotBusiness>();
        services.AddScoped<PromptBusiness>();
        services.AddScoped<AgentWebhookBusiness>();
        services.AddScoped<AgentsCacheBusiness>();

        // Salida generica de cambios de sesion para consumidores externos (owl.AgentWebhook, mig. 028).
        // El push FCM de sesiones esta retirado a proposito: el unico canal saliente son los webhooks.
        services.AddHttpClient(WebhookSessionStatusObserver.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<IAgentSessionObserver, WebhookSessionStatusObserver>();

        // Empuje en proceso hacia los clientes conectados (SSE /sessions/events). Singleton: los
        // Business son scoped y todos publican en el mismo bus.
        services.AddSingleton<IAgentSessionChangeFeed, AgentSessionChangeFeed>();
        services.AddSingleton<AgentOutputSignal>();

        // Managers de agentes directos (singletons: el contenedor los DisposeAsync al apagar el host,
        // lo que mata los procesos CLI hijos).
        services.AddSingleton<IAgentQuestionCoordinator, AgentQuestionCoordinator>();
        services.AddSingleton<IAgentQuestionStore, SqlAgentQuestionStore>();
        services.AddSingleton<ICodexAppServerSessionManager, CodexAppServerSessionManager>();
        services.AddSingleton<IClaudeAgentSessionManager, ClaudeAgentSessionManager>();
        services.AddSingleton<IPiRpcSessionManager, PiRpcSessionManager>();
        services.AddSingleton<IGrokAcpSessionManager, GrokAcpSessionManager>();

        // Los mismos singletons publicados como IAgentProvider: el runtime y el Business solo ven el
        // contrato comun, asi que anadir un proveedor = una linea aqui (mas su manager).
        services.AddSingleton<IAgentProvider>(sp => sp.GetRequiredService<IClaudeAgentSessionManager>());
        services.AddSingleton<IAgentProvider>(sp => sp.GetRequiredService<ICodexAppServerSessionManager>());
        services.AddSingleton<IAgentProvider>(sp => sp.GetRequiredService<IPiRpcSessionManager>());
        services.AddSingleton<IAgentProvider>(sp => sp.GetRequiredService<IGrokAcpSessionManager>());
        services.AddSingleton<IAgentProviderRegistry, AgentProviderRegistry>();

        // Identidad del llamante. Default mono-usuario; OwlAgents.Api lo sustituye por la API key.
        services.AddScoped<IAgentCallerContext, SingleUserAgentCallerContext>();

        services.AddSingleton<ILocalAgentRuntime, LocalAgentRuntime>();
        return services;
    }
}
