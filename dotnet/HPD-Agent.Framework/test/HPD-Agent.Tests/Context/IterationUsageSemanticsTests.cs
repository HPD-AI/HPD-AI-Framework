using FluentAssertions;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Middleware.V2;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Context;

/// <summary>
/// Proposal 059 finding 2: each model call's input already contains the whole context, so the sum of usage across
/// iterations is a cost total, never a context size. The latest call's usage is what describes the context.
/// </summary>
public class IterationUsageSemanticsTests
{
    private static BeforeIterationContext ContextAfter(params long[] inputTokensPerIteration)
    {
        var state = AgentLoopState.InitialSafe([], "run", "agent");
        foreach (var input in inputTokensPerIteration)
            state = state.WithAccumulatedUsage(new UsageDetails { InputTokenCount = input, OutputTokenCount = 10 });
        return MiddlewareTestHelpers.CreateBeforeIterationContext(iteration: inputTokensPerIteration.Length, state: state);
    }

    [Fact]
    public void PreviousIterationsUsage_IsTheCostTotal_NotTheContextSize()
    {
        var context = ContextAfter(100_000, 110_000, 120_000);

        context.PreviousIterationsUsage!.InputTokenCount.Should().Be(330_000);
        context.LatestIterationUsage!.InputTokenCount.Should().Be(120_000);
    }

    [Fact]
    public void LatestIterationUsage_SkipsIterationsWithoutUsage()
    {
        var state = AgentLoopState.InitialSafe([], "run", "agent")
            .WithAccumulatedUsage(new UsageDetails { InputTokenCount = 90_000 })
            .WithAccumulatedUsage(null);
        var context = MiddlewareTestHelpers.CreateBeforeIterationContext(iteration: 2, state: state);

        context.LatestIterationUsage!.InputTokenCount.Should().Be(90_000);
    }

    [Fact]
    public void LatestIterationUsage_IsNullOnTheFirstIteration()
    {
        MiddlewareTestHelpers.CreateBeforeIterationContext().LatestIterationUsage.Should().BeNull();
    }
}
