using OwlAgents.Contracts.Agents;

namespace OwlAgents.Core.Services.Agents;

// Capacidad OPCIONAL de un proveedor: listar y adoptar sesiones nativas que ya existen en el host y que
// OwlCore no creo (hoy solo Codex, con `thread/list` + `thread/resume`). Se declara con
// Capabilities.SupportsSessionListing.
//
// Existe para que la API pueda ofrecer /sessions/native y /sessions/import de forma agnostica en vez de
// exponer rutas del protocolo de Codex.
public interface IAgentNativeSessionBrowser
{
    Task<IReadOnlyList<NativeAgentSessionData>> ListNativeSessionsAsync(int limit,
        CancellationToken ct = default);

    // Deja la sesion nativa lista para recibir turnos (cargarla en el proceso del proveedor si hace
    // falta). Idempotente.
    Task AdoptNativeSessionAsync(string externalSessionId, CancellationToken ct = default);

    // Transcript de texto acotado para que /sessions/import cree un historial Owl visible. Los
    // proveedores que no puedan leerlo pueden devolver vacio sin impedir el resume nativo.
    Task<IReadOnlyList<NativeSessionTranscriptItem>> ReadNativeTranscriptAsync(
        string externalSessionId, CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<NativeSessionTranscriptItem>>([]);
}

public sealed record NativeSessionTranscriptItem(
    string SourceId,
    string Role,
    string Text,
    string? Detail = null,
    DateTime? Ts = null);
