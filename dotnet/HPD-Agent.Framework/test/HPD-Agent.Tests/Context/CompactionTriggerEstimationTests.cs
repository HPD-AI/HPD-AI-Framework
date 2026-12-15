using FluentAssertions;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Context;

public class CompactionTriggerEstimationTests
{
    private static readonly ChatMessage[] ToolHeavyHistory =
    [
        new(ChatRole.User, "run it"),
        new(ChatRole.Tool, [new FunctionResultContent("c1", new string('x', 50_000))])
    ];

    [Fact]
    public void InputTokenTrigger_FiresOnToolHeavyHistory()
    {
        // Legacy ToString-based estimate counted the tool result as ~45 chars (about 12 tokens).
        CompactionMiddleware.ShouldCompact(new InputTokenCompactionTrigger(10_000), ToolHeavyHistory)
            .Should().BeTrue();
    }

    [Fact]
    public void PercentageTrigger_FiresOnToolHeavyHistory()
    {
        CompactionMiddleware.ShouldCompact(
                new ContextPercentageCompactionTrigger(0.5), ToolHeavyHistory, usableInputBudget: 20_000)
            .Should().BeTrue();
    }

    [Fact]
    public void InstructionsAndTools_ContributeToTrigger()
    {
        var messages = new[] { new ChatMessage(ChatRole.User, "hi") };
        var trigger = new InputTokenCompactionTrigger(500);
        CompactionMiddleware.ShouldCompact(trigger, messages).Should().BeFalse();
        CompactionMiddleware.ShouldCompact(trigger, messages, new string('i', 4_000)).Should().BeTrue();

        var tool = AIFunctionFactory.Create(
            (string q) => q, "t", new string('d', 4_000));
        CompactionMiddleware.ShouldCompact(trigger, messages, null, [tool]).Should().BeTrue();
    }
}
