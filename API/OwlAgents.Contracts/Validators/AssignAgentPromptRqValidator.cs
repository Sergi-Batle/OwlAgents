using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class AssignAgentPromptRqValidator : OwlBaseRqValidator<AssignAgentPromptRq>
{
    public AssignAgentPromptRqValidator()
    {
        RuleFor(x => x.AgentID).GreaterThan(0);
        RuleFor(x => x.PromptID).GreaterThan(0);
    }
}

