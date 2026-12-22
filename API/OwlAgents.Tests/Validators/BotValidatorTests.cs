using System.Runtime.Serialization;
using FluentValidation;
using OwlAgents.Api.Agents;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Cache;
using OwlAgents.Contracts.Validators;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Validators;

public sealed class BotValidatorTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("#000000")]
    [InlineData("#aBcD09")]
    public void Optional_fields_and_hex_colors_are_valid(string? color)
    {
        new AddBotRqValidator().ValidateAndThrow(new AddBotRq { BotShapeTypeID = 1, Color = color });
        new UpdateBotRqValidator().ValidateAndThrow(new UpdateBotRq { BotID = 1, BotShapeTypeID = 1, Color = color });
    }

    [Theory]
    [InlineData("")]
    [InlineData("red")]
    [InlineData("#abc")]
    [InlineData("#11223344")]
    [InlineData("#12GG34")]
    [InlineData(" #112233")]
    [InlineData("#112233\n")]
    public void Invalid_colors_are_rejected_on_add_and_update(string color)
    {
        Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(
            new AddBotRq { BotShapeTypeID = 1, Color = color }));
        Assert.Throws<ValidationException>(() => new UpdateBotRqValidator().ValidateAndThrow(
            new UpdateBotRq { BotID = 1, BotShapeTypeID = 1, Color = color }));
    }

    [Fact]
    public void Name_boundary_and_optional_reference_ids_are_validated()
    {
        new AddBotRqValidator().ValidateAndThrow(new AddBotRq { Name = new string('a', 100), BotShapeTypeID = 1 });
        Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(
            new AddBotRq { Name = new string('a', 101), BotShapeTypeID = 1 }));
        Assert.Throws<ValidationException>(() => new UpdateBotRqValidator().ValidateAndThrow(
            new UpdateBotRq { BotID = 1, Name = new string('a', 101), BotShapeTypeID = 1 }));
        Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(new AddBotRq()));
        Assert.Throws<ValidationException>(() => new UpdateBotRqValidator().ValidateAndThrow(new UpdateBotRq { BotShapeTypeID = 1 }));
        foreach (var id in new[] { 0, -1 })
        {
            Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(
                new AddBotRq { BotShapeTypeID = 1, AgentID = id }));
            Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(
                new AddBotRq { BotShapeTypeID = 1, SkillID = id }));
            Assert.Throws<ValidationException>(() => new UpdateBotRqValidator().ValidateAndThrow(
                new UpdateBotRq { BotID = 1, BotShapeTypeID = 1, AgentID = id, SkillID = id }));
            Assert.Throws<ValidationException>(() => new DeleteBotRqValidator().ValidateAndThrow(new DeleteBotRq { BotID = id }));
        }
    }

    [Fact]
    public void Validators_use_the_shared_business_error_format()
    {
        var bot = Assert.Throws<ValidationException>(() => new AddBotRqValidator().ValidateAndThrow(new AddBotRq()));
        var preset = Assert.Throws<ValidationException>(() => new AddAgentSessionConfigRqValidator()
            .ValidateAndThrow(new AddAgentSessionConfigRq()));
        Assert.Equal((400, AgentErrorCodes.Validation), AgentExceptionHandler.Classify(bot));
        Assert.Equal(AgentExceptionHandler.Classify(preset), AgentExceptionHandler.Classify(bot));
    }

    [Fact]
    public void Cache_members_are_appended_after_the_existing_contract()
    {
        var members = typeof(GetAgentsCacheRs).GetProperties().Select(p =>
            (p.Name, Order: p.GetCustomAttributes(typeof(DataMemberAttribute), false)
                .Cast<DataMemberAttribute>().Single().Order)).ToArray();
        Assert.Equal(Enumerable.Range(1, 12), members.Select(x => x.Order).Order());
        Assert.Contains(("Bots", 11), members);
        Assert.Contains(("BotShapeTypes", 12), members);
        Assert.Empty(new GetAgentsCacheRs().Bots);
        Assert.Empty(new GetAgentsCacheRs().BotShapeTypes);
    }
}
