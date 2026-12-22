using FluentValidation;
using OwlAgents.Contracts.Lookups;

namespace OwlAgents.Contracts.Validators;

public sealed class UpdateSkillRqValidator : OwlBaseRqValidator<UpdateSkillRq>
{
    public UpdateSkillRqValidator()
    {
        RuleFor(x => x.SkillID).GreaterThan(0);
    }
}
