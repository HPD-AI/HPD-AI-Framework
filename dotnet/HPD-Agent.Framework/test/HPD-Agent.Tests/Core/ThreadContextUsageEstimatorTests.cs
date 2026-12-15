using FluentAssertions;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Core;

public class ThreadContextUsageEstimatorTests
{
    [Fact]
    public async Task EstimateAsync_FallsBackToRoughMessageEstimate()
    {
        var thread = new Thread("session-1", "main");
        thread.AddMessage(new ChatMessage(ChatRole.User, "12345678"));
        thread.AddMessage(new ChatMessage(ChatRole.Assistant, "12345678"));
        var estimator = new ThreadContextUsageEstimator();

        var usage = await estimator.EstimateAsync(thread, new AgentRunConfig());

        usage.LastObservedInputTokens.Should().BeNull();
        usage.EstimatedInputTokens.Should().Be(4);
        usage.EffectiveInputTokens.Should().Be(4);
        usage.UsageRatio.Should().BeNull();
        usage.IsEstimate.Should().BeTrue();
        usage.Source.Should().Be("rough-message-estimate");
    }

    [Fact]
    public async Task EstimateAsync_WithoutModelLookup_ReturnsUsageWithoutWindowOrRatio()
    {
        var thread = new Thread("session-1", "main");
        thread.AddMessage(new ChatMessage(ChatRole.User, "12345678"));
        var estimator = new ThreadContextUsageEstimator();

        var usage = await estimator.EstimateAsync(thread, new AgentRunConfig());

        usage.ContextWindow.Should().BeNull();
        usage.EffectiveInputTokens.Should().Be(2);
        usage.UsageRatio.Should().BeNull();
    }

    private static Thread ThreadOf(int chars)
    {
        var thread = new Thread("session-1", "main");
        thread.AddMessage(new ChatMessage(ChatRole.User, new string('x', chars)));
        return thread;
    }

    private static ModelDescriptor Model(long? window, long? input) => new()
    {
        Key = new ModelKey("openai", "platform", "gpt-test"),
        Limits = new ModelLimits(window, input, null)
    };

    [Fact]
    public async Task EstimateAsync_WindowKnown_FillsModelFieldsAndRatioFromInputLimit()
    {
        // 400 chars => 100 tokens; the per-request input limit (1000) wins over the window (4000).
        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            ThreadOf(400), new AgentRunConfig(), Model(4000, 1000));

        usage.ProviderKey.Should().Be("openai");
        usage.ModelId.Should().Be("gpt-test");
        usage.ContextWindow.Should().Be(4000);
        usage.EffectiveInputTokens.Should().Be(100);
        usage.UsageRatio.Should().BeApproximately(0.1, 1e-9);
        usage.Source.Should().Be("rough-message-estimate+model-catalog");
    }

    [Fact]
    public async Task EstimateAsync_OnlyWindowKnown_RatioUsesWindow_AndIsNotClamped()
    {
        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            ThreadOf(400), new AgentRunConfig(), Model(50, null));

        usage.UsageRatio.Should().BeApproximately(2.0, 1e-9);
    }

    [Fact]
    public async Task EstimateAsync_WindowAboveIntRange_IsNotClamped()
    {
        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            ThreadOf(40), new AgentRunConfig(), Model(5_000_000_000L, null));

        usage.ContextWindow.Should().Be(5_000_000_000L);
    }

    [Fact]
    public async Task EstimateAsync_DescriptorWithoutLimits_KeepsNullsAndSaysWhy()
    {
        var usage = await new ThreadContextUsageEstimator().EstimateAsync(
            ThreadOf(400), new AgentRunConfig(), Model(null, null));

        usage.ModelId.Should().Be("gpt-test");
        usage.ContextWindow.Should().BeNull();
        usage.UsageRatio.Should().BeNull();
        usage.Source.Should().Be("rough-message-estimate; no-model-limits");
    }

    [Fact]
    public async Task EstimateAsync_NoDescriptor_KeepsNullsAndSaysWhy()
    {
        var estimator = new ThreadContextUsageEstimator();

        var unknown = await estimator.EstimateAsync(ThreadOf(400), new AgentRunConfig(), null);
        var failed = await estimator.EstimateAsync(ThreadOf(400), new AgentRunConfig(), null, "model-lookup-failed");

        unknown.ProviderKey.Should().BeNull();
        unknown.ContextWindow.Should().BeNull();
        unknown.UsageRatio.Should().BeNull();
        unknown.EffectiveInputTokens.Should().Be(100);
        unknown.Source.Should().Be("rough-message-estimate; no-model-descriptor");
        failed.Source.Should().Be("rough-message-estimate; model-lookup-failed");
    }
}
