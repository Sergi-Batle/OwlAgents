using FluentValidation;
using OwlAgents.Contracts.Prompts;

namespace OwlAgents.Contracts.Validators;

public sealed class UpdatePromptRqValidator : OwlBaseRqValidator<UpdatePromptRq>
{
    public UpdatePromptRqValidator()
    {
        RuleFor(x => x.PromptID).GreaterThan(0);
        RuleFor(x => x.Value).NotEmpty();
        RuleFor(x => x.Name).MaximumLength(100);
    }
}
