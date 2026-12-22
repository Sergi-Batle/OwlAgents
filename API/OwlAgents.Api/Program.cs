using OwlAgents.Api.Agents;
using OwlAgents.Api.Endpoints;
using OwlAgents.BaseTypes.Options;
using OwlAgents.Core.DependencyInjection;
using OwlAgents.Core.Services.AgentRuntime;

var postgresSwitch = args.Contains("--postgres", StringComparer.Ordinal);
var migrateOnly = args.Contains("--migrate", StringComparer.Ordinal);
var hostArgs = args.Where(a => a is not "--postgres" and not "--migrate").ToArray();
var builder = WebApplication.CreateBuilder(hostArgs);
var postgres = AgentHostProfile.Configure(builder.Configuration, postgresSwitch, () =>
    builder.Configuration.AddJsonFile("appsettings.PostgreSql.json", optional: false)
        .AddUserSecrets<Program>(optional: true).AddEnvironmentVariables().AddCommandLine(hostArgs));

// Store local runtime data and generated credentials outside the checkout.
var appDataDir = AgentRuntimePaths.DataDirectory(builder.Configuration["Agents:DataDirectory"]);

builder.Services.AddProblemDetails();
// Errores de negocio -> ProblemDetails con codigo estable (AgentErrorCodes) en vez de 500 opaco.
builder.Services.AddExceptionHandler<AgentExceptionHandler>();

// Los listados de agentes son JSON grande y repetitivo (la cache de arranque pasa de 900 KB). Los
// MimeTypes por defecto ya cubren application/json. text/event-stream se excluye a proposito: el
// middleware agruparia el stream de /sessions/{id}/stream y el cliente no veria nada hasta el
// cierre. La exclusion la refuerza el propio endpoint con Content-Encoding: identity.
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.ExcludedMimeTypes = ["text/event-stream"];
});

// Runtime de agentes. AdminToken (secreto de aprovisionamiento de maquinas y de clientes API) se
// resuelve como el resto de secretos Owl: appsettings -> env -> fichero.
builder.Services.Configure<AgentRuntimeOptions>(builder.Configuration.GetSection(AgentRuntimeOptions.SectionName));
if (postgres)
    builder.Services.AddOptions<AgentRuntimeOptions>()
        .Validate(AgentHostProfile.ValidateLocalOptions, "PostgreSQL requiere el perfil local seguro.")
        .ValidateOnStart();
builder.Services.PostConfigure<AgentRuntimeOptions>(opts =>
{
    if (!string.IsNullOrWhiteSpace(opts.AdminToken)) return;
    var secret = ResolveSecret(
        Path.Combine(appDataDir, "agents-admin-token.txt"),
        ("AgentsAdminToken", null, "env:process:AgentsAdminToken"),
        ("AgentsAdminToken", EnvironmentVariableTarget.User, "env:user:AgentsAdminToken"),
        ("AgentsAdminToken", EnvironmentVariableTarget.Machine, "env:machine:AgentsAdminToken"),
        ("Agents__AdminToken", null, "env:process:Agents__AdminToken"),
        ("Agents__AdminToken", EnvironmentVariableTarget.User, "env:user:Agents__AdminToken"),
        ("Agents__AdminToken", EnvironmentVariableTarget.Machine, "env:machine:Agents__AdminToken"));
    if (!string.IsNullOrWhiteSpace(secret.Value)) opts.AdminToken = secret.Value;
});
// Secreto HMAC de las credenciales de sesion de los mensajes entre agentes (mig. 118). Mismo orden
// appsettings -> env -> fichero; si no hay ninguno se genera el fichero una vez, para que las
// credenciales ya entregadas sobrevivan a un reinicio. Si ni eso se puede, queda efimero (aviso en log).
builder.Services.PostConfigure<AgentRuntimeOptions>(opts =>
{
    if (!string.IsNullOrWhiteSpace(opts.SessionTokenSecret)) return;
    var path = Path.Combine(appDataDir, "agents-session-token-secret.txt");
    var secret = ResolveSecret(path,
        ("AgentsSessionTokenSecret", null, "env:process:AgentsSessionTokenSecret"),
        ("AgentsSessionTokenSecret", EnvironmentVariableTarget.User, "env:user:AgentsSessionTokenSecret"),
        ("AgentsSessionTokenSecret", EnvironmentVariableTarget.Machine, "env:machine:AgentsSessionTokenSecret"),
        ("Agents__SessionTokenSecret", null, "env:process:Agents__SessionTokenSecret"));
    if (string.IsNullOrWhiteSpace(secret.Value))
    {
        try
        {
            Directory.CreateDirectory(appDataDir);
            var generated = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48));
            // CreateNew: si otro proceso lo acaba de crear, se lee el suyo en vez de pisarlo.
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream)) writer.Write(generated);
            secret = (generated, "file:generated");
        }
        catch (IOException) when (File.Exists(path))
        {
            secret = (File.ReadAllText(path).Trim(), "file:existing");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            secret = ("", "missing");
        }
    }
    if (!string.IsNullOrWhiteSpace(secret.Value)) opts.SessionTokenSecret = secret.Value;
});

// Motor de sesiones + proveedores + catalogo + biblioteca de prompts.
builder.Services.AddOwlAgents();
// Cuota de suscripcion Grok; HTTP siempre sale al host de facturacion fijo.
builder.Services.AddHttpClient("GrokBilling", http => http.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton(sp => new GrokQuotaService(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("GrokBilling")));

// ---- Superficie publica de agentes: identidad, autorizacion, cuotas y CORS ----
var agentOptions = builder.Configuration.GetSection(AgentRuntimeOptions.SectionName)
    .Get<AgentRuntimeOptions>() ?? new AgentRuntimeOptions();

builder.Services.AddHttpContextAccessor();
// Contrato publicado: /openapi/v1.json describe la superficie versionada /api/v1/agents.
builder.Services.AddOpenApi();
// Sustituye al default mono-usuario de AddOwlAgents: el propietario sale de la API key si la hay.
builder.Services.AddScoped<OwlAgents.Core.Services.Agents.IAgentCallerContext, HttpAgentCallerContext>();

builder.Services.AddAuthentication(AgentApiKeyHandler.SchemeName)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, AgentApiKeyHandler>(
        AgentApiKeyHandler.SchemeName, _ => { });
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AgentSessionEndpoints.PolicyName, policy =>
    {
        // La API mantiene API keys para peticiones remotas y clientes cloud.
        // Solo un peer socket de loopback, sin cabeceras de autenticacion, conserva
        // acceso anonimo con el owner historico owl (OwlDesktop y CLI local).
        policy.AddAuthenticationSchemes(AgentApiKeyHandler.SchemeName)
            .RequireAssertion(context => AgentApiAuthorization.IsAllowed(
                context, agentOptions.RequireApiKey, agentOptions.AllowAnonymousLoopback));
    });

// Cuota por cliente API (0 = sin limite). Particion por ClientId; sin key, por IP.
if (agentOptions.RateLimitPerMinute > 0)
    builder.Services.AddRateLimiter(limiter =>
    {
        limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
        limiter.AddPolicy(AgentSessionEndpoints.PolicyName, context =>
            System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
                context.User.FindFirst(AgentApiKeyHandler.ClientIdClaim)?.Value
                    ?? context.Connection.RemoteIpAddress?.ToString() ?? "anon",
                _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
                {
                    PermitLimit = agentOptions.RateLimitPerMinute,
                    Window = TimeSpan.FromMinutes(1)
                }));
    });

if (agentOptions.AllowedOrigins.Length > 0)
    builder.Services.AddCors(cors => cors.AddPolicy(AgentSessionEndpoints.PolicyName, policy => policy
        .WithOrigins(agentOptions.AllowedOrigins)
        .AllowAnyHeader()
        .AllowAnyMethod()));

// SignalR (hub saliente de bridges) + registro de conexiones + emisor de comandos.
builder.Services.AddSignalR();
builder.Services.AddSingleton<IAgentBridgeRegistry, AgentBridgeRegistry>();
builder.Services.AddSingleton<IAgentCommandSender, AgentCommandSender>();
// Bridge local in-process: registra la maquina de este host y despacha las sesiones a los managers
// directos (claude/codex/pi/grok). Ver Agents:LocalRuntime* en config.
builder.Services.AddHostedService<LocalAgentRuntimeWorker>();
// Esperas durables: evalua owl.AgentWait sin clientes conectados (Agents:WaitCoordinator*).
builder.Services.AddHostedService<AgentWaitCoordinatorWorker>();

builder.Services.AddSingleton<OwlAgents.Database.PostgreSql.PostgresSchemaMigrator>();
builder.Services.AddSingleton<PostgresLocalHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PostgresLocalHost>());
var app = builder.Build();
if (postgres)
{
    try
    {
        var localHost = app.Services.GetRequiredService<PostgresLocalHost>();
        await PostgresStartup.InitializeAsync(localHost.AcquireLeaseAsync,
            app.Services.GetRequiredService<OwlAgents.Database.PostgreSql.PostgresSchemaMigrator>().ApplyAsync,
            localHost.BootstrapAsync, migrateOnly);
    }
    catch { await app.DisposeAsync(); throw; }
    if (migrateOnly) { await app.DisposeAsync(); return; }
}
else if (migrateOnly) throw new InvalidOperationException("--migrate requiere el proveedor PostgreSql.");

// Lo primero del pipeline: un middleware que ya haya escrito la respuesta no se puede comprimir.
app.UseResponseCompression();

// Siempre activo: el handler de agentes convierte las excepciones de negocio en ProblemDetails.
app.UseExceptionHandler();
app.UseStatusCodePages();

if (agentOptions.AllowedOrigins.Length > 0) app.UseCors(AgentSessionEndpoints.PolicyName);
app.UseAuthentication();
app.UseAuthorization();
if (agentOptions.RateLimitPerMinute > 0) app.UseRateLimiter();

app.MapGet("/health", async (OwlAgents.Database.Infrastructure.IAgentDbConnectionFactory db, CancellationToken ct) =>
{
    await using var connection = await db.OpenAsync(ct);
    await using var command = connection.CreateCommand(); command.CommandText="SELECT 1";
    await command.ExecuteScalarAsync(ct); return Results.Ok(new { status="healthy", service="OwlAgents" });
});
app.MapGet("/api/v1/agents/identity", () => Results.Ok(new { service="OwlAgents", databaseProvider=builder.Configuration["Database:Provider"] ?? "SqlServer", localOnly=agentOptions.LocalOnly }))
    .RequireAuthorization(AgentSessionEndpoints.PolicyName);
app.MapOpenApi();

app.MapAgentSessionEndpoints();
app.MapVisualSessionEndpoints();
app.MapProviderQuotaEndpoints();
app.MapAgentConfigEndpoints();
app.MapBotEndpoints();
app.MapAgentLookupEndpoints();
app.MapPromptEndpoints();
app.MapCodexEndpoints();

app.Run();

static (string Value, string Source) ResolveSecret(string filePath, params (string Name, EnvironmentVariableTarget? Target, string Source)[] candidates)
{
    foreach (var candidate in candidates)
    {
        var value = candidate.Target is null
            ? Environment.GetEnvironmentVariable(candidate.Name)
            : Environment.GetEnvironmentVariable(candidate.Name, candidate.Target.Value);

        if (!string.IsNullOrWhiteSpace(value)) return (value, candidate.Source);
    }

    if (File.Exists(filePath))
    {
        var value = File.ReadAllText(filePath).Trim();
        if (!string.IsNullOrWhiteSpace(value)) return (value, $"file:{Path.GetFileName(filePath)}");
    }

    return ("", "missing");
}
