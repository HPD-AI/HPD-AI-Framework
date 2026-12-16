using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Validation;
using Xunit;

namespace HPD.Agent.Tests.Session;

/// <summary>059 Decision 5: a percentage trigger or target must declare what happens when limits are unknown.</summary>
public sealed class CompactionPolicyValidationTests
{
    private static List<string> Validate(AutomaticCompactionPolicy policy)
    {
        var errors = new List<string>();
        AgentConfigValidator.ValidateAutomaticCompactionPolicy(policy, errors);
        return errors;
    }

    private static AutomaticCompactionPolicy Policy(
        CompactionTrigger trigger, CompactionTrigger? unknown = null, CompactionTarget? target = null) => new()
    {
        Trigger = trigger,
        WhenLimitsUnknown = unknown,
        Target = target,
        Compaction = CompactionMiddlewareTests.Removal()
    };

    [Fact]
    public void PercentageTrigger_WithoutFallback_FailsWithTheStableCode() =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.7)))
            .Should().ContainSingle().Which.Should().StartWith("compaction_limits_fallback_required")
            .And.Contain("WhenLimitsUnknown");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PercentageTrigger_WithAbsoluteFallback_IsValid(bool turnCount) =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.7),
                turnCount ? new TurnCountCompactionTrigger(20) : new InputTokenCompactionTrigger(100_000)))
            .Should().BeEmpty();

    [Fact]
    public void AbsoluteTriggers_NeedNoFallback()
    {
        Validate(Policy(new TurnCountCompactionTrigger(5))).Should().BeEmpty();
        Validate(Policy(new InputTokenCompactionTrigger(5_000))).Should().BeEmpty();
    }

    [Fact]
    public void PercentageTarget_WithAbsoluteTrigger_StillRequiresAFallback() =>
        Validate(Policy(new InputTokenCompactionTrigger(5_000), target: new ContextPercentageCompactionTarget(0.4)))
            .Should().ContainSingle().Which.Should().StartWith("compaction_limits_fallback_required");

    [Fact]
    public void Fallback_MustNotBeAPercentage() =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.7), new ContextPercentageCompactionTrigger(0.5)))
            .Should().Contain(e => e.Contains("not a percentage"));

    [Fact]
    public void Fallback_IsValidatedLikeAnyTrigger() =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.7), new TurnCountCompactionTrigger(0)))
            .Should().ContainSingle().Which.Should().Contain("Turns must be greater than zero");

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public void PercentageBounds_AreEnforced(double percentage)
    {
        var fallback = new TurnCountCompactionTrigger(3);
        Validate(Policy(new ContextPercentageCompactionTrigger(percentage), fallback)).Should().ContainSingle();
        Validate(Policy(new TurnCountCompactionTrigger(3), fallback, new ContextPercentageCompactionTarget(percentage)))
            .Should().ContainSingle();
    }

    [Fact]
    public void Target_MustBeBelowThePercentageTrigger() =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.5), new TurnCountCompactionTrigger(3),
                new ContextPercentageCompactionTarget(0.5)))
            .Should().ContainSingle().Which.Should().Contain("below the percentage trigger");

    [Fact]
    public void ValidPercentageTarget_IsAccepted() =>
        Validate(Policy(new ContextPercentageCompactionTrigger(0.7), new TurnCountCompactionTrigger(3),
                new ContextPercentageCompactionTarget(0.4)))
            .Should().BeEmpty();

    [Fact]
    public void ConfigValidation_RunsThePolicyRules()
    {
        var config = new AgentConfig
        {
            Name = "a",
            Compaction = new CompactionConfig { Automatic = Policy(new ContextPercentageCompactionTrigger(0.7)) }
        };

        AgentConfigValidator.Validate(config).Should().Contain(e => e.StartsWith("compaction_limits_fallback_required"));
    }

    [Fact]
    public void RunConfigPolicy_WithoutFallback_FailsWithTheStableCode()
    {
        var run = new AgentRunConfig
        {
            Compaction = new CompactionConfigOverrides { Automatic = Policy(new ContextPercentageCompactionTrigger(0.7)) }
        };

        var act = () => AgentRunConfigSnapshot.CloneCompaction(run.Compaction, null);

        act.Should().Throw<AgentRunConfigurationException>().Which.Code.Should().Be("compaction_limits_fallback_required");
    }

    [Fact]
    public void PolicyShape_RoundTripsThroughJson()
    {
        var policy = Policy(new ContextPercentageCompactionTrigger(0.7), new TurnCountCompactionTrigger(20),
            new ContextPercentageCompactionTarget(0.4));
        var options = new JsonSerializerOptions { TypeInfoResolver = HPDJsonContext.Default };

        var json = JsonSerializer.Serialize(policy, options);
        var back = JsonSerializer.Deserialize<AutomaticCompactionPolicy>(json, options);

        json.Should().Contain("\"contextPercentage\"").And.NotContain("TotalInputTokens");
        back.Should().BeEquivalentTo(policy);
    }
}
