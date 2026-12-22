using FluentValidation;
using OwlAgents.Contracts.Agents;

namespace OwlAgents.Contracts.Validators;

public sealed class DeleteBotRqValidator : OwlBaseRqValidator<DeleteBotRq>
{
    public DeleteBotRqValidator()
    {
        RuleFor(x => x.BotID).GreaterThan(0);
    }
}
