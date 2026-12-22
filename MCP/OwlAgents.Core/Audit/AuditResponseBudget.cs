using System.Text.Json;
using System.Text.Json.Serialization;

namespace OwlAgents.Core.Audit;

internal static class AuditResponseBudget
{
    // Default JSON escaping is conservative compared to the MCP SDK's relaxed encoder.
    // Include the text summary and reserve space for MCP timestamps/protocol framing.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private static int Size<T>(T result, Func<T, string> describe) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        { structuredContent = result, content = new[] { new { type = "text", text = describe(result) } } }, Json).Length + 512;

    public static TResult Page<T, TResult>(IReadOnlyList<T> candidates, AuditFilter filter, AuditCoverage coverage,
        Func<IReadOnlyList<T>, AuditCoverage, bool, int, TResult> create, Func<TResult, string> describe)
    {
        var maximum = filter.MaxResponseBytes!.Value;
        var textLength = filter.MaxTextLength;
        var diagnosticsCut = false;
        TResult Make(int count, bool cut) => create(candidates.Take(count).ToArray(), coverage, cut || diagnosticsCut, textLength);
        bool Fits(int count, bool cut) => Size(Make(count, cut), describe) <= maximum;

        // Coverage belongs to the response too; retain its exact total even when locations cannot fit.
        while (!Fits(0, true) && coverage.Diagnostics.Count > 0)
        {
            coverage = coverage with { Diagnostics = coverage.Diagnostics.Take(coverage.Diagnostics.Count / 2).ToArray(), DiagnosticsTruncated = true };
            diagnosticsCut = true;
        }
        if (!Fits(0, true)) throw new ArgumentException("maxResponseBytes cannot hold response metadata; increase the configured budget.");
        if (Fits(candidates.Count, false)) return Make(candidates.Count, false);

        // Never return a zero-sized page with a stationary cursor. Shorten text for an oversized
        // first item, but never discard evidence/IDs silently. Irreducible metadata is an error.
        while (candidates.Count > 0 && !Fits(1, true) && textLength > 0) textLength /= 2;
        while (candidates.Count > 0 && !Fits(1, true) && coverage.Diagnostics.Count > 0)
        {
            coverage = coverage with { Diagnostics = coverage.Diagnostics.Take(coverage.Diagnostics.Count / 2).ToArray(), DiagnosticsTruncated = true };
            diagnosticsCut = true;
        }
        if (candidates.Count > 0 && !Fits(1, true))
            throw new ArgumentException("maxResponseBytes cannot hold one item and its evidence; increase the configured budget.");
        var low = 0;
        var high = candidates.Count;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Fits(middle, true)) low = middle; else high = middle - 1;
        }
        return Make(low, true);
    }
}
