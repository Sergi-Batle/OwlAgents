using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class UpdateAgentSessionConfigRqValidator : OwlBaseRqValidator<UpdateAgentSessionConfigRq>
{
    public UpdateAgentSessionConfigRqValidator()
    {
        RuleFor(x => x.AgentSessionConfigID).GreaterThan(0);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.AgentID).GreaterThan(0);
        RuleFor(x => x.PromptID).GreaterThan(0).When(x => x.PromptID.HasValue);
        RuleFor(x => x.TicketStatusID).GreaterThan(0).When(x => x.TicketStatusID.HasValue);
    }
}
