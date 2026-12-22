using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class UpdateBotRqValidator : OwlBaseRqValidator<UpdateBotRq>
{
    public UpdateBotRqValidator()
    {
        RuleFor(x => x.BotID).GreaterThan(0);
        RuleFor(x => x.Name).MaximumLength(100);
        RuleFor(x => x.BotShapeTypeID).GreaterThan(0);
        RuleFor(x => x.AgentID).GreaterThan(0).When(x => x.AgentID.HasValue);
        RuleFor(x => x.SkillID).GreaterThan(0).When(x => x.SkillID.HasValue);
        RuleFor(x => x.Color).Matches(@"\A#[0-9A-Fa-f]{6}\z").When(x => x.Color is not null);
    }
}
