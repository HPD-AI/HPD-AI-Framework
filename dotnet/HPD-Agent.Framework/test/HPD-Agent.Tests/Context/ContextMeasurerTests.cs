using System.Text.Json;
using FluentAssertions;
using HPD.Agent.Providers;
using Microsoft.Extensions.AI;
using Xunit;

namespace HPD.Agent.Tests.Context;

public class ContextMeasurerTests
{
    private const string Provider = "test";
    private const string Model = "fake-model";

    private static ChatMessage Msg(string id, ChatRole role, string text) =>
        new(role, text) { MessageId = id };

    private static ChatMessage ToolResult(string id, int chars) =>
        new(ChatRole.Tool, [new FunctionResultContent("call-1", new string('x', chars))]) { MessageId = id };

    private static AIFunction Tool(string name, string description = "does things") =>
        AIFunctionFactory.Create(() => "ok", name, description);

    private static List<ChatMessage> History() =>
    [
        Msg("m1", ChatRole.User, new string('u', 4_000)),
        Msg("m2", ChatRole.Assistant, "calling a tool"),
        ToolResult("m3", 8_000),
    ];

    private static AgentTurnFinishedEvent Event(
        IReadOnlyList<ChatMessage> sent,
        string? instructions,
        IReadOnlyList<AITool>? tools,
        long input = 150_000,
        long output = 40,
        ProviderOperationOutcome outcome = ProviderOperationOutcome.Succeeded,
        ProviderAttemptKind kind = ProviderAttemptKind.Initial,
        ProviderClientFamily family = ProviderClientFamily.Chat,
        string provider = Provider,
        string model = Model,
        long sequence = 1) =>
        new("turn", 0, "attempt", "op", 1, family, outcome,
            new UsageDetails { InputTokenCount = input, OutputTokenCount = output },
            provider, model, "resp", kind,
            ContextAnchor.Create(sent, instructions, tools, provider, model))
        { ThreadSequenceNumber = sequence };

    private static ContextMeasurementRequest Next(
        IEnumerable<ChatMessage> messages, string? instructions = null, IReadOnlyList<AITool>? tools = null,
        string provider = Provider, string model = Model) =>
        new(messages.ToList(), provider, model, instructions, tools);

    [Fact]
    public void Anchor_PlusOneToolResult_MeasuresBetweenAnchorAndAnchorPlusTail_WhateverTheEstimatorRatio()
    {
        var sent = History();
        var anchor = Event(sent, "be brief", [Tool("a")]);
        var next = new List<ChatMessage>(sent)
        {
            Msg("m4", ChatRole.Assistant, "here is the result"),
            ToolResult("m5", 8_000), // 2,000 estimated tokens
        };

        var measurement = ContextMeasurer.Measure(anchor, Next(next, "be brief", [Tool("a")]));

        measurement.Confidence.Should().Be(ContextUsageConfidence.Anchored);
        measurement.AnchorInputTokens.Should().Be(150_000);
        measurement.EstimatedNextInputTokens.Should().BeInRange(150_000, 155_000);
        measurement.TailTokens.Should().Be(measurement.EstimatedNextInputTokens - 150_000);
    }

    [Fact]
    public void Anchored_ReplyIsNeverBelowReportedOutputTokens()
    {
        var sent = History();
        var anchor = Event(sent, null, null, output: 5_000);
        var next = new List<ChatMessage>(sent) { Msg("m4", ChatRole.Assistant, "short") };

        var measurement = ContextMeasurer.Measure(anchor, Next(next));

        measurement.EstimatedNextInputTokens.Should().BeGreaterThanOrEqualTo(155_000);
    }

    [Fact]
    public void NoTail_MeasuresExactlyTheAnchor()
    {
        var sent = History();
        var measurement = ContextMeasurer.Measure(Event(sent, null, null), Next(sent));

        measurement.EstimatedNextInputTokens.Should().Be(150_000);
        measurement.Confidence.Should().Be(ContextUsageConfidence.Anchored);
    }

    [Fact]
    public void ChangedInstructions_ReplaceTheRecordedEstimateInsteadOfAddingToIt()
    {
        var sent = History();
        var oldInstructions = new string('i', 400);       // 100 tokens
        var newInstructions = new string('j', 4_000);     // 1,000 tokens
        var anchor = Event(sent, oldInstructions, null);

        var measurement = ContextMeasurer.Measure(anchor, Next(sent, newInstructions));

        measurement.EstimatedNextInputTokens.Should().Be(150_000 + 900);
    }

    [Fact]
    public void ChangedToolSet_ReplacesTheRecordedToolEstimate()
    {
        var sent = History();
        var before = new AITool[] { Tool("a") };
        var after = new AITool[] { Tool("a"), Tool("b", new string('d', 4_000)) };
        var anchor = Event(sent, null, before);
        var expectedDelta = ChatRequestTokenEstimator.EstimateTools(after) - ChatRequestTokenEstimator.EstimateTools(before);

        var measurement = ContextMeasurer.Measure(anchor, Next(sent, null, after));

        measurement.EstimatedNextInputTokens.Should().Be(150_000 + expectedDelta);
        expectedDelta.Should().BeGreaterThan(1_000);
    }

    [Fact]
    public void UnsuppliedInstructionsAndTools_AreAssumedUnchanged()
    {
        var sent = History();
        var anchor = Event(sent, new string('i', 4_000), [Tool("a")]);

        ContextMeasurer.Measure(anchor, Next(sent)).EstimatedNextInputTokens.Should().Be(150_000);
    }

    [Fact]
    public void ChangedModel_FallsBackToTheWholeRequestEstimate()
    {
        var sent = History();
        var measurement = ContextMeasurer.Measure(Event(sent, null, null), Next(sent, model: "other-model"));

        measurement.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        measurement.AnchorInputTokens.Should().BeNull();
        measurement.AnchorRejectedReason.Should().Be("model_changed");
        measurement.EstimatedNextInputTokens.Should().Be(ChatRequestTokenEstimator.EstimateMessages(sent));
    }

    [Fact]
    public void ChangedProvider_AndUnknownModel_FallBack()
    {
        var sent = History();
        var anchor = Event(sent, null, null);

        ContextMeasurer.Measure(anchor, Next(sent, provider: "other")).Confidence.Should().Be(ContextUsageConfidence.Estimated);
        ContextMeasurer.Measure(anchor, new ContextMeasurementRequest(sent, null, null)).AnchorInputTokens.Should().BeNull();
    }

    [Fact]
    public void RewrittenPrefix_InvalidatesTheAnchor_ForCompactionForkAndRewind()
    {
        var sent = History();
        var anchor = Event(sent, null, null);

        // Compaction: the older messages were replaced by a summary with a new identity.
        var compacted = new List<ChatMessage> { Msg("summary", ChatRole.Assistant, "summary"), sent[2] };
        ContextMeasurer.Measure(anchor, Next(compacted)).AnchorRejectedReason.Should().Be("prefix_changed");

        // Rewind: the next request is shorter than the anchored request.
        ContextMeasurer.Measure(anchor, Next(sent.Take(2))).AnchorRejectedReason.Should().Be("prefix_changed");

        // A message changed identity inside the prefix.
        var swapped = new List<ChatMessage>(sent) { [1] = Msg("other", ChatRole.Assistant, "calling a tool") };
        ContextMeasurer.Measure(anchor, Next(swapped)).Confidence.Should().Be(ContextUsageConfidence.Estimated);
    }

    [Fact]
    public void ReorderedPrefix_InvalidatesTheAnchor()
    {
        var sent = History();
        var reordered = new List<ChatMessage> { sent[1], sent[0], sent[2] };

        ContextMeasurer.Measure(Event(sent, null, null), Next(reordered)).AnchorInputTokens.Should().BeNull();
    }

    [Fact]
    public void Anchor_RecordedWithADifferentEstimatorVersion_IsUnusable()
    {
        var sent = History();
        var anchor = Event(sent, null, null);
        anchor = anchor with { Anchor = anchor.Anchor! with { EstimatorVersion = "older/v0" } };

        ContextMeasurer.Measure(anchor, Next(sent)).AnchorRejectedReason.Should().Be("estimator_version_changed");
    }

    [Theory]
    [InlineData(ProviderOperationOutcome.Failed, ProviderAttemptKind.Initial, ProviderClientFamily.Chat)]
    [InlineData(ProviderOperationOutcome.Cancelled, ProviderAttemptKind.Initial, ProviderClientFamily.Chat)]
    [InlineData(ProviderOperationOutcome.Succeeded, ProviderAttemptKind.Continuation, ProviderClientFamily.Chat)]
    [InlineData(ProviderOperationOutcome.Succeeded, ProviderAttemptKind.Initial, ProviderClientFamily.Realtime)]
    public void FailedCancelledContinuationAndRealtimeCalls_NeverAnchor(
        ProviderOperationOutcome outcome, ProviderAttemptKind kind, ProviderClientFamily family)
    {
        var sent = History();
        var evt = Event(sent, null, null, outcome: outcome, kind: kind, family: family);

        ContextMeasurer.FindLatestAnchor([evt]).Should().BeNull();
        ContextMeasurer.Measure(evt, Next(sent)).AnchorInputTokens.Should().BeNull();
    }

    [Fact]
    public void CallWithNoReportedInput_NeverAnchors()
    {
        var sent = History();
        ContextMeasurer.FindLatestAnchor([Event(sent, null, null, input: 0)]).Should().BeNull();
    }

    [Fact]
    public void FindLatestAnchor_PicksTheNewestUsableCall_SkippingLaterFailures()
    {
        var sent = History();
        var first = Event(sent, null, null, input: 100, sequence: 1);
        var second = Event(sent, null, null, input: 200, sequence: 2);
        var failed = Event(sent, null, null, input: 300, sequence: 3, outcome: ProviderOperationOutcome.Failed);

        ContextMeasurer.FindLatestAnchor([first, second, failed]).Should().BeSameAs(second);
    }

    [Fact]
    public void NoAnchor_EstimatesTheWholeRequest()
    {
        var sent = History();
        var tools = new AITool[] { Tool("a") };
        var measurement = ContextMeasurer.Measure(null, Next(sent, "be brief", tools));

        var expected = ChatRequestTokenEstimator.EstimateRequest(sent, "be brief", tools).TotalTokens;
        measurement.EstimatedNextInputTokens.Should().Be(expected);
        measurement.TailTokens.Should().Be(expected);
        measurement.Confidence.Should().Be(ContextUsageConfidence.Estimated);
        measurement.AnchorRejectedReason.Should().BeNull();
    }

    [Fact]
    public void UnmeasurableContent_YieldsConservativeConfidence()
    {
        var odd = new ChatMessage(ChatRole.User, [new TextContent("x"), new OddContent()]) { MessageId = "m1" };

        ContextMeasurer.Measure(null, Next([odd])).Confidence.Should().Be(ContextUsageConfidence.Conservative);
    }

    private sealed class OddContent : AIContent;

    [Fact]
    public void ContextAnchor_NeedsEveryMessageIdentity()
    {
        var anonymous = new List<ChatMessage> { new(ChatRole.User, "hi") };

        ContextAnchor.Create(anonymous, null, null, Provider, Model).Should().BeNull();
        ContextAnchor.Create(History(), null, null, null, Model).Should().BeNull();
    }

    [Fact]
    public void ContextAnchor_HoldsOnlyHashesAndCounts_NoContent()
    {
        var secret = "sk-very-secret-credential";
        var sent = new List<ChatMessage> { Msg("m1", ChatRole.User, "my password is hunter2") };
        var anchor = ContextAnchor.Create(sent, "instructions with " + secret, [Tool("a")], Provider, Model)!;

        var json = JsonSerializer.Serialize(anchor);

        json.Should().NotContain("hunter2").And.NotContain(secret);
        anchor.MessageCount.Should().Be(1);
        anchor.EstimatorVersion.Should().Be(ChatRequestTokenEstimator.FallbackVersion);
    }
}
