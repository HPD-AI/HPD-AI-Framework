using HPD.Agent.TUI.Threads;
using Microsoft.Extensions.AI;
using static HPD.Agent.TUI.Tests.Threads.Ev;

namespace HPD.Agent.TUI.Tests.Threads;

/// <summary>Ported from typescript/hpd-agent-headless-ui/__tests__/thread-usage.test.ts.</summary>
public sealed class ThreadUsageTests
{
    private static (UsageDetails, string?, string?) Op(string provider, string model, long input, long output, long cached = 0)
        => (Tokens(input, output, input + output, cached), provider, model);

    private static MessageTurnFinishedEvent Finished(string turn, params (UsageDetails, string?, string?)[] operations)
        => TurnFinished(turn, Usage(operations));

    [Fact]
    public void Turns_AreKeptByModel_AndTheThreadAddsUp()
    {
        var usage = new ThreadUsageExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [usage] }).Project(
            TurnStarted("turn1"),
            Finished("turn1", Op("openai", "gpt", 1000, 100), Op("openai", "gpt", 1200, 50, 1000)),
            TurnStarted("turn2"),
            Finished("turn2", Op("anthropic", "claude", 500, 20)));
        var state = projection.GetExtensionState(usage);

        var turn = state.GetTurn("turn1")!;
        var model = Assert.Single(turn.Models);
        Assert.Equal("gpt", model.ModelId);
        Assert.Equal(2, model.Calls);
        Assert.Equal(2200, model.Usage.InputTokenCount);
        Assert.Equal(150, model.Usage.OutputTokenCount);
        Assert.Equal(1000, model.Usage.CachedInputTokenCount);
        Assert.Equal(2350, ThreadUsage.Tokens(turn.Usage));

        var total = state.Total!;
        Assert.Equal(2, total.Turns);
        Assert.Equal(2870, ThreadUsage.Tokens(total.Usage));
        Assert.Equal(["gpt", "claude"], total.Models.Select(entry => entry.ModelId));
    }

    [Fact]
    public void ReplayedTurn_CountsOnce()
    {
        var usage = new ThreadUsageExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [usage] });

        projection.Apply(Finished("turn1", Op("openai", "gpt", 1000, 100)));
        projection.Apply(Finished("turn1", Op("openai", "gpt", 1000, 100)), new ThreadEventContext { Phase = ThreadEventPhase.Replay });

        Assert.Equal(1100, ThreadUsage.Tokens(projection.GetExtensionState(usage).Total!.Usage));
    }

    [Fact]
    public void CachedInput_IsPricedAtTheCacheRate_AndAModelWithoutAPriceMakesItIncomplete()
    {
        ThreadModelUsage[] models =
        [
            new("openai", "gpt", 1, new UsageDetails { InputTokenCount = 1_000_000, CachedInputTokenCount = 500_000, OutputTokenCount = 100_000 }),
            new("local", "llama", 1, new UsageDetails { InputTokenCount = 10, OutputTokenCount = 10 })
        ];

        var cost = ThreadUsage.EstimateCost(models, (provider, _) => provider == "openai" ? new ModelTokenPrice(2, 8, 0.5m) : null)!;

        Assert.Equal(0.5m * 2 + 0.5m * 0.5m + 0.1m * 8, cost.Usd);
        Assert.False(cost.Complete);
        Assert.Null(ThreadUsage.EstimateCost(models, (_, _) => null));
    }

    [Fact]
    public void LastCall_IsTheTurnsFinalModelCall()
    {
        var usage = new ThreadUsageExtension();
        var projection = new ThreadProjection(new ThreadProjectionOptions { Extensions = [usage] })
            .Project(Finished("turn1", Op("openai", "gpt", 1000, 100), Op("openai", "gpt", 1400, 30)));

        var turn = projection.GetExtensionState(usage).GetTurn("turn1")!;
        Assert.Equal(2, turn.Calls);
        Assert.Equal(1400, turn.LastCall.Usage.InputTokenCount);
    }
}
