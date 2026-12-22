namespace OwlAgents.BaseTypes.Enums.Agents;

// Estado interno del backend para una sesion de agente. El backend es la fuente de verdad; las
// transiciones las mueven los managers directos (SessionStarted / SessionStatusChanged /
// ReconcileSessions) o comandos del cliente (StopSession). Valores estables 0..7: los clientes
// serializan el int.
public enum SessionStatus
{
    // Sin determinar: maquina offline o sesion ausente inesperadamente. Se resuelve en el proximo
    // ReconcileSessions.
    Unknown = 0,

    // La API acepto StartSession y persistio la fila, pero el manager aun no ha confirmado nada.
    Queued = 1,

    // El manager lanzo el proceso del agente; aun sin ExternalSessionId confirmado.
    Starting = 2,

    // Agente activo/trabajando (turno en curso).
    Running = 3,

    // Agente idle esperando input (fin de turno). Sale a Running con el siguiente send; si el
    // proceso se libero por idle, el send lo resucita via resume (claude --resume / pi --continue).
    Idle = 4,

    // Fin correcto reportado por el agente (codex turn completed).
    Completed = 5,

    // Detenida por StopSession (interrupt/abort + kill del proceso).
    Stopped = 6,

    // Error: el CLI murio a mitad de turno, turno con error, o provider no autenticado.
    Failed = 7
}
