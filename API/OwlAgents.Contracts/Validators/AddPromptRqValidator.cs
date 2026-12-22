using FluentValidation;
using OwlAgents.Contracts.Prompts;

namespace OwlAgents.Contracts.Validators;

public sealed class AddPromptRqValidator : OwlBaseRqValidator<AddPromptRq>
{
    public AddPromptRqValidator()
    {
        RuleFor(x => x.Value).NotEmpty();
        RuleFor(x => x.Name).MaximumLength(100);
    }
}
