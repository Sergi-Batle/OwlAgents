namespace OwlAgents.Core.Models;

/// <summary>Cuota de la cuenta Grok; campos de cuota ausentes son desconocidos, nunca cero.</summary>
public sealed record ProviderQuotaProduct(string Product, decimal UsagePercent);

/// <summary>
/// Propiedades opcionales: el MCP omite null en structuredContent y su output schema
/// no debe marcarlas como obligatorias cuando el proveedor no las facilita.
/// </summary>
public sealed class ProviderQuotaResult
{
    public string Provider { get; init; } = "grok";
    public string Status { get; init; } = "unavailable";
    public string Window { get; init; } = "unknown";
    public decimal? UsedPercent { get; init; }
    public decimal? RemainingPercent { get; init; }
    public DateTimeOffset? PeriodStart { get; init; }
    public DateTimeOffset? ResetsAt { get; init; }
    public IReadOnlyList<ProviderQuotaProduct> ProductUsage { get; init; } = [];
    public string Source { get; init; } = "grok-cli-billing";
    public DateTimeOffset ObservedAt { get; init; }
    public string Freshness { get; init; } = "fresh";
    public string? Detail { get; init; }
    public decimal? OnDemandCap { get; init; }
    public decimal? OnDemandUsed { get; init; }
}
