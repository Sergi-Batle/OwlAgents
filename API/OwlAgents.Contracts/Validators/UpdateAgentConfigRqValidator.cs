using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class UpdateAgentConfigRqValidator : OwlBaseRqValidator<UpdateAgentConfigRq>
{
    public UpdateAgentConfigRqValidator()
    {
        RuleFor(x => x.AgentConfigID).GreaterThan(0);
        RuleFor(x => x.LlmTypeID).GreaterThan(0);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.DefaultThinking).MaximumLength(20);
    }
}
