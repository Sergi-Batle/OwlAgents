using OwlAgents.BaseTypes.Entities.Agents;
using OwlAgents.BaseTypes.Enums.Agents;

namespace OwlAgents.Core.Services.Agents;

// Punto de extension del motor de sesiones: el host reacciona a los cambios de estado sin que el motor
// conozca su dominio. Aqui viven hoy la captura del plan (producto Owl) y el push FCM al movil, que
// antes estaban cableados dentro de AgentSessionBusiness.
//
// Contrato: solo se invoca en transiciones REALES (previous != session.Status); un observer que lance
// no rompe la transicion (el motor loguea y sigue con el resto).
public interface IAgentSessionObserver
{
    Task OnStatusChangedAsync(AgentSessionData session, SessionStatus previous, string? reason,
        CancellationToken ct = default);

    Task OnUsageChangedAsync(AgentSessionData session, SessionUsageData usage,
        CancellationToken ct = default) => Task.CompletedTask;

    Task OnCompactionAsync(AgentSessionData session, SessionCompactionData compaction,
        CancellationToken ct = default) => Task.CompletedTask;
}
