using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class UnassignAgentPromptRqValidator : OwlBaseRqValidator<UnassignAgentPromptRq>
{
    public UnassignAgentPromptRqValidator() => RuleFor(x => x.AgentPromptID).GreaterThan(0);
}

