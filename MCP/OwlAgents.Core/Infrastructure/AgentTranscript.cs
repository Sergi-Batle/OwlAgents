using System.Text;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Infrastructure;

/// <summary>
/// Pliega las filas append-only de <c>owl.AgentSessionOutput</c> en los mensajes logicos que un
/// humano (o un agente) espera leer. Una fila NO es un mensaje: el escritor del backend
/// (<c>SessionOutputWriter</c>) trocea cada mensaje en filas <c>part</c> y lo cierra con una fila
/// <c>final</c> o <c>rewrite</c>, sin borrar nunca lo ya escrito.
///
/// Regla exacta, la misma que aplica OwlDesktop en <c>Services/ChatTranscriptMerger.cs</c>:
/// <list type="bullet">
/// <item><c>part</c> concatena su Chunk al texto acumulado del mensaje.</item>
/// <item><c>final</c> concatena su Chunk (sufijo, normalmente vacio) y sella el mensaje.</item>
/// <item><c>rewrite</c> SUSTITUYE todo el texto acumulado por su Chunk y sella el mensaje.</item>
/// </list>
/// Una fila sin MessageId es su propio mensaje: es el formato legacy, donde el agrupador era el
/// stream y no habia troceado.
/// </summary>
public static class AgentTranscript
{
    /// <summary>Streams que el CLI muestra por defecto: la respuesta del agente y nada mas.</summary>
    public const string DefaultStream = "agent";

    /// <summary>Valor de <c>--stream</c> que no filtra nada.</summary>
    public const string AllStreams = "all";

    public static IReadOnlyList<AgentMessage> Fold(
        IEnumerable<SessionOutputData>? rows, string? stream = AllStreams)
    {
        if (rows is null)
        {
            return [];
        }

        var filter = NormalizeStream(stream);
        var order = new List<string>();
        var buffers = new Dictionary<string, Buffer>(StringComparer.Ordinal);

        foreach (var row in rows.OrderBy(row => row.Seq))
        {
            if (row is null)
            {
                continue;
            }

            var rowStream = string.IsNullOrWhiteSpace(row.Stream) ? DefaultStream : row.Stream.Trim();
            if (filter is not null && !string.Equals(rowStream, filter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Sin MessageId cada fila es su propio mensaje: agruparlas por stream mezclaria
            // respuestas distintas que solo comparten canal.
            var key = string.IsNullOrWhiteSpace(row.MessageId)
                ? $"seq:{row.Seq}"
                : $"id:{row.MessageId}";

            if (!buffers.TryGetValue(key, out var buffer))
            {
                buffer = new Buffer(row.MessageId, rowStream, row.Seq, row.Ts);
                buffers.Add(key, buffer);
                order.Add(key);
            }

            buffer.Apply(row, rowStream);
        }

        return [.. order.Select(key => buffers[key].ToMessage())];
    }

    /// <summary>
    /// Texto plano de una tanda de mensajes, con prefijo de stream cuando no es la respuesta del
    /// agente para que un tool call no se confunda con lo que el agente respondio.
    /// </summary>
    public static string Render(IReadOnlyList<AgentMessage> messages)
    {
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            var body = message.Text.Trim();
            var title = message.Title?.Trim();
            if (body.Length == 0 && string.IsNullOrEmpty(title))
            {
                continue;
            }

            if (text.Length > 0)
            {
                text.Append('\n');
            }

            if (!string.Equals(message.Stream, DefaultStream, StringComparison.OrdinalIgnoreCase))
            {
                text.Append('[').Append(message.Stream).Append(']');
                if (!string.IsNullOrEmpty(title))
                {
                    text.Append(' ').Append(title);
                }

                if (body.Length > 0)
                {
                    text.Append('\n');
                }
            }

            text.Append(body);
        }

        return text.ToString();
    }

    /// <summary>Valida el valor de <c>--stream</c> y devuelve el filtro, o null para todos.</summary>
    public static string? NormalizeStream(string? stream)
    {
        var value = (stream ?? AllStreams).Trim();
        if (value.Length == 0 || string.Equals(value, AllStreams, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return value.ToLowerInvariant();
    }

    private sealed class Buffer
    {
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _detail = new();
        private readonly string? _messageId;
        private readonly long _firstSeq;

        public Buffer(string? messageId, string stream, long firstSeq, DateTime ts)
        {
            _messageId = messageId;
            _firstSeq = firstSeq;
            Stream = stream;
            LastSeq = firstSeq;
            Ts = ts;
        }

        public void Apply(SessionOutputData row, string rowStream)
        {
            Stream = rowStream;
            LastSeq = Math.Max(LastSeq, row.Seq);
            if (row.Ts > Ts)
            {
                Ts = row.Ts;
            }

            if (!string.IsNullOrEmpty(row.Title))
            {
                Title = row.Title;
            }

            if (!string.IsNullOrEmpty(row.Detail))
            {
                _detail.Append(row.Detail);
            }

            var phase = string.IsNullOrWhiteSpace(row.Phase) ? "final" : row.Phase.Trim();
            if (string.Equals(phase, "rewrite", StringComparison.OrdinalIgnoreCase))
            {
                _text.Clear();
                _text.Append(row.Chunk);
                Sealed = true;
                return;
            }

            _text.Append(row.Chunk);
            if (string.Equals(phase, "final", StringComparison.OrdinalIgnoreCase))
            {
                Sealed = true;
            }
        }

        public AgentMessage ToMessage() => new(
            Stream,
            _firstSeq,
            LastSeq,
            Ts,
            _text.ToString(),
            _messageId,
            Title,
            _detail.Length > 0 ? _detail.ToString() : null,
            Sealed);

        private string Stream { get; set; }

        private long LastSeq { get; set; }

        private DateTime Ts { get; set; }

        private string? Title { get; set; }

        private bool Sealed { get; set; }
    }
}
