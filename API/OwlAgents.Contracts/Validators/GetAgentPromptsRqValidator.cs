using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class GetAgentPromptsRqValidator : OwlBaseRqValidator<GetAgentPromptsRq>
{
    public GetAgentPromptsRqValidator() => RuleFor(x => x.AgentID).GreaterThan(0);
}

