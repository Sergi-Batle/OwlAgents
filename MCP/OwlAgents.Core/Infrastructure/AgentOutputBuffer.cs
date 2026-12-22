using System.Text.Json;
using OwlAgents.Core.Models;

namespace OwlAgents.Core.Infrastructure;

// A page stops before an unreturned row, so afterSeq always resumes without a gap.
internal sealed class AgentOutputBuffer(long afterSeq, string? stream, int maximumBytes, int maximumRows)
{
    public List<SessionOutputData> Rows { get; } = [];
    public long Cursor { get; private set; } = afterSeq;
    public bool LimitReached { get; private set; }
    private long _bytes;

    public IReadOnlyList<SessionOutputData> Accept(IReadOnlyList<SessionOutputData> batch)
    {
        var accepted = new List<SessionOutputData>();
        foreach (var row in batch.OrderBy(row => row.Seq))
        {
            if (row.Seq <= Cursor) continue;
            var selected = stream is null || string.Equals(
                string.IsNullOrWhiteSpace(row.Stream) ? AgentTranscript.DefaultStream : row.Stream.Trim(),
                stream, StringComparison.OrdinalIgnoreCase);
            if (selected)
            {
                var size = JsonSerializer.SerializeToUtf8Bytes(row).Length;
                // Rows are atomic. Deliver one oversized row rather than return a stationary cursor.
                if (Rows.Count > 0 && (Rows.Count >= maximumRows || _bytes + size > maximumBytes))
                {
                    LimitReached = true;
                    break;
                }
                Rows.Add(row);
                _bytes += size;
            }
            Cursor = Math.Max(Cursor, row.Seq);
            accepted.Add(row);
        }
        return accepted;
    }
    public void Advance(long cursor) { if (!LimitReached) Cursor = Math.Max(Cursor, cursor); }
}
