using OwlAgents.Core.Audit;

namespace OwlAgents.Cli;

public sealed record AuditCommand : OwlCommand
{
    public required string Operation { get; init; }
    public AuditFilter Filter { get; init; } = new();
}
