using FluentValidation;
using OwlAgents.Contracts.Agents;
using OwlAgents.Contracts.Lookups;
using OwlAgents.Contracts.Prompts;
using OwlAgents.Contracts.Validators;
using Xunit;

namespace OwlAgents.Tests.Validators;

// Contrato de escritura del servidor de agentes: validaciones de los Rq de prompts y de las
// configuraciones owl.Agent.
public class ValidatorTests
{
    [Fact]
    public void AddPrompt_requires_value()
    {
        Assert.Throws<ValidationException>(() =>
            new AddPromptRqValidator().ValidateAndThrow(new AddPromptRq { Value = "" }));
        new AddPromptRqValidator().ValidateAndThrow(new AddPromptRq { Value = "x" });
    }

    [Fact]
    public void AddPrompt_name_over_100_rejected()
    {
        var rq = new AddPromptRq { Value = "x", Name = new string('a', 101) };
        Assert.Throws<ValidationException>(() => new AddPromptRqValidator().ValidateAndThrow(rq));
    }

    [Fact]
    public void UpdatePrompt_valid_passes()
    {
        var rq = new UpdatePromptRq { PromptID = 1, Value = "x", Name = "ok" };
        new UpdatePromptRqValidator().ValidateAndThrow(rq);
    }

    [Fact]
    public void UpdateSkill_requires_positive_id()
    {
        Assert.Throws<ValidationException>(() =>
            new UpdateSkillRqValidator().ValidateAndThrow(new UpdateSkillRq { SkillID = 0 }));
        new UpdateSkillRqValidator().ValidateAndThrow(new UpdateSkillRq { SkillID = 1 });
    }

    [Fact]
    public void DeletePrompt_requires_positive_id()
    {
        var rq = new DeletePromptRq { PromptID = 0 };
        Assert.Throws<ValidationException>(() => new DeletePromptRqValidator().ValidateAndThrow(rq));
    }

    [Fact]
    public void AgentPrompt_requests_require_positive_ids()
    {
        Assert.Throws<ValidationException>(() =>
            new GetAgentPromptsRqValidator().ValidateAndThrow(new GetAgentPromptsRq()));
        Assert.Throws<ValidationException>(() =>
            new AssignAgentPromptRqValidator().ValidateAndThrow(new AssignAgentPromptRq { AgentID = 1 }));
        Assert.Throws<ValidationException>(() =>
            new UnassignAgentPromptRqValidator().ValidateAndThrow(new UnassignAgentPromptRq()));
    }

    [Fact]
    public void AddAgent_rejects_invalid_or_duplicate_prompt_ids()
    {
        var validator = new AddAgentConfigRqValidator();

        Assert.Throws<ValidationException>(() => validator.ValidateAndThrow(new AddAgentConfigRq
        {
            LlmTypeID = 1,
            Name = "Agente",
            PromptIDs = [0]
        }));
        Assert.Throws<ValidationException>(() => validator.ValidateAndThrow(new AddAgentConfigRq
        {
            LlmTypeID = 1,
            Name = "Agente",
            PromptIDs = [1, 1]
        }));
    }

    [Fact]
    public void AgentConfig_requests_reject_an_overlong_default_thinking()
    {
        var level = new string('x', 21);

        Assert.Throws<ValidationException>(() => new AddAgentConfigRqValidator().ValidateAndThrow(
            new AddAgentConfigRq { LlmTypeID = 1, Name = "Agente", DefaultThinking = level }));
        Assert.Throws<ValidationException>(() => new UpdateAgentConfigRqValidator().ValidateAndThrow(
            new UpdateAgentConfigRq
            {
                AgentConfigID = 1, LlmTypeID = 1, Name = "Agente", DefaultThinking = level
            }));
    }

    [Fact]
    public void UpdateAgent_requires_positive_ids_and_name()
    {
        var validator = new UpdateAgentConfigRqValidator();

        Assert.Throws<ValidationException>(() => validator.ValidateAndThrow(new UpdateAgentConfigRq
        {
            AgentConfigID = 0,
            LlmTypeID = 1,
            Name = "Agente"
        }));
        Assert.Throws<ValidationException>(() => validator.ValidateAndThrow(new UpdateAgentConfigRq
        {
            AgentConfigID = 1,
            LlmTypeID = 0,
            Name = "Agente"
        }));
        Assert.Throws<ValidationException>(() => validator.ValidateAndThrow(new UpdateAgentConfigRq
        {
            AgentConfigID = 1,
            LlmTypeID = 1,
            Name = ""
        }));
    }
}
