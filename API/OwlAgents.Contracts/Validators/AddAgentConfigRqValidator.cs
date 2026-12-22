using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class AddAgentConfigRqValidator : OwlBaseRqValidator<AddAgentConfigRq>
{
    public AddAgentConfigRqValidator()
    {
        RuleFor(x => x.LlmTypeID).GreaterThan(0);
        RuleFor(x => x.Name).NotEmpty().MaximumLength(100);
        RuleFor(x => x.DefaultThinking).MaximumLength(20);
        RuleForEach(x => x.PromptIDs).GreaterThan(0);
        RuleFor(x => x.PromptIDs)
            .Must(promptIds => promptIds.Count == promptIds.Distinct().Count())
            .WithMessage("Los prompts no pueden estar repetidos.");
    }
}
