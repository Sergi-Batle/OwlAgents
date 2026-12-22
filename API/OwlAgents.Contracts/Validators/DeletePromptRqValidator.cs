using FluentValidation;
using OwlAgents.Contracts.Prompts;

namespace OwlAgents.Contracts.Validators;

public sealed class DeletePromptRqValidator : OwlBaseRqValidator<DeletePromptRq>
{
    public DeletePromptRqValidator()
    {
        RuleFor(x => x.PromptID).GreaterThan(0);
    }
}
