namespace OwlAgents.BaseTypes.Options;

// Configuracion del subsistema de agentes directos del backend.
public sealed class AgentRuntimeOptions
{
    public const string SectionName = "Agents";
    public string? DataDirectory { get; set; }
    public bool LocalOnly { get; set; }

    // Codex corre directo via `codex app-server`. Vacio => codex.exe se resuelve por PATH.
    public bool CodexAppServerEnabled { get; set; } = true;
    public string? CodexExePath { get; set; }
    // Stop admitting new turns when the owned app-server tree exceeds this limit.
    // Recycle only after all active turns finish; 0 disables the limit.
    public int CodexMaxDescendantProcesses { get; set; } = 128;

    // Claude Code CLI headless (stream-json). Vacio => PATH -> %UserProfile%\.local\bin\claude.exe
    // -> %AppData%\npm\claude.cmd.
    public string? ClaudeExePath { get; set; }

    // pi en modo rpc (JSONL). Vacio => PATH -> %AppData%\npm\pi.cmd -> %LocalAppData%\pnpm\pi.CMD.
    public string? PiExePath { get; set; }

    // Grok Build CLI en modo ACP (`grok agent stdio`). Vacio => PATH -> %UserProfile%\.grok\bin\grok.exe
    // -> %AppData%\npm\grok.cmd.
    public string? GrokExePath { get; set; }

    // Minutos sin turno activo tras los que el proceso claude/pi/grok de una sesion se mata; el
    // siguiente send lo respawnea con resume (claude --resume / pi --continue / grok session/load).
    public int AgentIdleMinutes { get; set; } = 30;

    // Raiz de los session-dir de pi (uno por sesion). Vacio => %ProgramData%\OwlCore\pi-sessions.
    public string? PiSessionRootDir { get; set; }

    // Provider por defecto si el movil no especifica uno.
    public string DefaultProvider { get; set; } = "claude";

    // Exige API key (owl.AgentApiClient, mig. 027) en la superficie /api/agents y /api/v1/agents. En
    // false la API sigue abierta y todas las sesiones pertenecen al propietario historico 'owl', que es
    // lo que mantiene funcionando a OwlDesktop y OwlMobile sin cambios.
    public bool RequireApiKey { get; set; }

    // Excepcion limitada al mismo PC (peer TCP 127.0.0.1 o ::1), solo sin cabeceras
    // de autenticacion. En LAN, Tailscale y clientes cloud permanece RequireApiKey.
    // Valor por defecto false: la excepcion ha de activarse de manera explicita.
    public bool AllowAnonymousLoopback { get; set; }

    // Peticiones por minuto y cliente API (0 = sin limite). owl.AgentApiClient.RateLimitPerMinute
    // podra afinarlo por consumidor.
    public int RateLimitPerMinute { get; set; }

    // Origenes permitidos por CORS para consumidores web. Vacio = no se habilita CORS.
    public string[] AllowedOrigins { get; set; } = [];

    // Acepta StartSessionRq.Repo/Worktree como RUTA LIBRE del cliente (comportamiento historico).
    // Con false solo se puede arrancar dentro de un owl.AgentWorkspace del catalogo (mig. 026), que es
    // lo que evita que quien alcance la API ejecute agentes en cualquier carpeta del host.
    public bool AllowRawPaths { get; set; } = true;

    // Providers que el backend acepta enrutar ("claude-code" queda como alias legacy de claude).
    public string[] AllowedProviders { get; set; } = ["claude", "claude-code", "codex", "pi", "grok"];

    // ---- Runtime local (managers directos claude/codex/pi/grok in-process) ----

    // Habilita el runtime local in-process: registra la maquina local en owl.AgentMachine y despacha
    // los comandos de sesion a los managers directos.
    public bool LocalRuntimeEnabled { get; set; } = true;

    // MachineId de la maquina local. Vacio => Environment.MachineName.
    public string? LocalMachineId { get; set; }

    // Cadencia del heartbeat local (presencia + reconciliacion in-memory + sweep de procesos idle).
    public int LocalHeartbeatSeconds { get; set; } = 30;

    // Secreto de aprovisionamiento para registrar maquinas via POST /api/agents/machines. Sin este
    // valor configurado el endpoint de registro queda deshabilitado (hay que sembrar owl.AgentMachine
    // por SQL). Se resuelve como el resto de secretos OwlCore (env/file) en Program.cs.
    public string? AdminToken { get; set; }

    // Segundos sin Heartbeat tras los que una maquina se considera offline y sus sesiones Running
    // pasan a Unknown (reaper).
    public int HeartbeatTimeoutSeconds { get; set; } = 90;

    // Maximo de lineas de salida retenidas por sesion (tope duro por filas). 0 = sin poda por filas.
    // La poda principal es por mensajes (MaxOutputMessagesPerSession).
    public int MaxOutputLinesPerSession { get; set; } = 5000;

    // Maximo de mensajes logicos retenidos por sesion (MessageId; filas legacy sin MessageId =
    // un mensaje cada una). 0 = sin poda por mensajes.
    public int MaxOutputMessagesPerSession { get; set; } = 500;

    // ---- Esperas durables (owl.AgentWait, mig. 117) ----
    // El coordinador solo OBSERVA: deriva eventos de la salida y el estado persistidos. Nunca
    // arranca, manda ni para sesiones; un timeout de cliente no cancela al agente.

    // Worker en segundo plano que evalua las esperas abiertas aunque no haya clientes conectados.
    public bool WaitCoordinatorEnabled { get; set; } = true;

    // Cadencia del worker. Con nada que evaluar duerme hasta 4 veces mas (max. 30 s).
    public int WaitCoordinatorIntervalSeconds { get; set; } = 5;

    // Limite global de esperas evaluadas por vuelta (las menos recientes primero).
    public int WaitCoordinatorBatchSize { get; set; } = 200;

    // Cuota de esperas abiertas por propietario.
    public int WaitMaxOpenPerOwner { get; set; } = 100;

    // Miembros por espera (pool). wait-any local admite 32.
    public int WaitMaxMembers { get; set; } = 32;

    // Plazo logico de observacion por defecto y maximo: vencido, la espera pasa a 'expired'.
    public int WaitDefaultDeadlineHours { get; set; } = 24;
    public int WaitMaxDeadlineHours { get; set; } = 168;

    // Dias que una espera cerrada sigue legible antes de purgarse.
    public int WaitRetentionDays { get; set; } = 7;

    // Separacion minima entre eventos 'progressed' de un miembro. 0 = solo el primero.
    public int WaitProgressEventSeconds { get; set; } = 60;

    // ---- Grupos y mensajes entre agentes (owl.AgentsGroup, mig. 118) ----

    // Profundidad maxima del arbol padre -> hijo (la raiz es 0). Corta delegaciones recursivas.
    public int AgentsGroupMaxDepth { get; set; } = 8;

    // Respuestas encadenadas maximas de un mensaje entre agentes (replyHandle). Corta el ping-pong.
    public int AgentMessageMaxHops { get; set; } = 6;

    // Mensajes identificados por remitente y minuto (0 = sin limite). En memoria del proceso.
    public int AgentMessageMaxPerMinute { get; set; } = 30;

    // Secreto HMAC de las credenciales de sesion (senderToken). Vacio => env / fichero
    // %ProgramData%\OwlCore\agents-session-token-secret.txt, que se genera si falta (Program.cs).
    // Cambiarlo invalida las credenciales ya entregadas: las siguientes entregas llevan las nuevas.
    public string? SessionTokenSecret { get; set; }

    // Tareas rpiv-todo. Enabled=false no extrae ni guarda. La tabla puede no existir todavia.
    public AgentTodoOptions Todos { get; set; } = new();

    public sealed class AgentTodoOptions
    {
        public bool Enabled { get; set; } = true;
        public bool BackfillOnRead { get; set; } = true;
    }
}
