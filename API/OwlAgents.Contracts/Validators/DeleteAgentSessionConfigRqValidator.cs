using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class DeleteAgentSessionConfigRqValidator : OwlBaseRqValidator<DeleteAgentSessionConfigRq>
{
    public DeleteAgentSessionConfigRqValidator()
    {
        RuleFor(x => x.AgentSessionConfigID).GreaterThan(0);
    }
}
