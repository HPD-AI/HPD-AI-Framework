// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.Evaluations.Evaluators.Deterministic;
using HPD.Agent.Evaluations.Tests.Infrastructure;

namespace HPD.Agent.Evaluations.Tests.Evaluators;

/// <summary>
/// Tests for tool-call deterministic evaluators:
/// - ToolWasCalledEvaluator
/// - ToolCallCountEvaluator
/// - ToolArgumentMatchesEvaluator
/// - NoToolsCalledEvaluator
/// - ToolCallOrderEvaluator
///
/// All evaluators require TurnEvaluationContextWrapper in additionalContext.
/// Missing context → error diagnostic, null metric value.
/// </summary>
public sealed class ToolCallEvaluatorTests
{
    private static readonly ChatResponse EmptyResponse =
        new([new ChatMessage(ChatRole.Assistant, "ok")]);

    // ── ToolWasCalledEvaluator ────────────────────────────────────────────────

    [Fact]
    public async Task ToolWasCalled_ToolPresent_ReturnsTrue()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("SearchTool")
            .BuildAsAdditionalContext();

        var result = await new ToolWasCalledEvaluator("SearchTool")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-was-called:SearchTool", true)
            .ShouldBeMarkedAsBuiltIn();
    }

    [Fact]
    public async Task ToolWasCalled_ToolAbsent_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("OtherTool")
            .BuildAsAdditionalContext();

        var result = await new ToolWasCalledEvaluator("SearchTool")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-was-called:SearchTool", false);
    }

    [Fact]
    public async Task ToolWasCalled_NoToolCalls_ReturnsFalse()
    {
        var ctx = new TestContextBuilder().BuildAsAdditionalContext(); // no tool calls

        var result = await new ToolWasCalledEvaluator("SearchTool")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-was-called:SearchTool", false);
    }

    [Fact]
    public async Task ToolWasCalled_NoContext_ReturnsErrorDiagnostic()
    {
        // No TurnEvaluationContextWrapper in additionalContext
        var result = await new ToolWasCalledEvaluator("SearchTool")
            .EvaluateAsync([], EmptyResponse, additionalContext: null);

        result.ShouldHaveErrorDiagnostic();
        // Metric value should be null (not set on error path)
        var metric = result.Metrics["tool-was-called:SearchTool"] as BooleanMetric;
        metric.Should().NotBeNull();
        metric!.Value.Should().BeNull();
    }

    [Fact]
    public async Task ToolWasCalled_MultipleTools_MatchesCorrectOne()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Tool1", callId: "c1")
            .WithToolCall("Tool2", callId: "c2")
            .WithToolCall("SearchTool", callId: "c3")
            .BuildAsAdditionalContext();

        var result = await new ToolWasCalledEvaluator("SearchTool")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-was-called:SearchTool", true);
    }

    // ── ToolCallCountEvaluator ────────────────────────────────────────────────

    [Fact]
    public async Task ToolCallCount_ExactMatch_ReturnsTrue()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Fetch", callId: "c1")
            .WithToolCall("Fetch", callId: "c2")
            .WithToolCall("Fetch", callId: "c3")
            .BuildAsAdditionalContext();

        var result = await new ToolCallCountEvaluator("Fetch", expectedCount: 3)
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-count:Fetch", true);
    }

    [Fact]
    public async Task ToolCallCount_Mismatch_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Fetch", callId: "c1")
            .BuildAsAdditionalContext();

        var result = await new ToolCallCountEvaluator("Fetch", expectedCount: 3)
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-count:Fetch", false);
        var metric = result.Metrics["tool-call-count:Fetch"] as BooleanMetric;
        metric!.Reason.Should().Contain("1").And.Contain("expected: 3");
    }

    [Fact]
    public async Task ToolCallCount_DifferentToolIgnored_CountsCorrectTool()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Other", callId: "c1")
            .WithToolCall("Fetch", callId: "c2")
            .WithToolCall("Other", callId: "c3")
            .BuildAsAdditionalContext();

        // Only 1 "Fetch" call, even though 3 total tool calls
        var result = await new ToolCallCountEvaluator("Fetch", expectedCount: 1)
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-count:Fetch", true);
    }

    // ── ToolArgumentMatchesEvaluator ──────────────────────────────────────────

    [Fact]
    public async Task ToolArgumentMatches_CorrectArgValue_ReturnsTrue()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", argsJson: """{"query":"capital of France","limit":5}""")
            .BuildAsAdditionalContext();

        var result = await new ToolArgumentMatchesEvaluator("Search", "query", "capital of France")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-argument-matches:Search.query", true);
    }

    [Fact]
    public async Task ToolArgumentMatches_WrongArgValue_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", argsJson: """{"query":"something else"}""")
            .BuildAsAdditionalContext();

        var result = await new ToolArgumentMatchesEvaluator("Search", "query", "capital of France")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-argument-matches:Search.query", false);
    }

    [Fact]
    public async Task ToolArgumentMatches_ArgKeyMissing_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", argsJson: """{"other_key":"value"}""")
            .BuildAsAdditionalContext();

        var result = await new ToolArgumentMatchesEvaluator("Search", "query", "paris")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-argument-matches:Search.query", false);
    }

    [Fact]
    public async Task ToolArgumentMatches_MalformedJson_SkipsAndReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", argsJson: "not-json{{")
            .BuildAsAdditionalContext();

        // Should not throw on malformed JSON — skips and returns false
        var result = await new ToolArgumentMatchesEvaluator("Search", "query", "paris")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-argument-matches:Search.query", false);
    }

    [Fact]
    public async Task ToolArgumentMatches_MatchesAnyCallWithThatTool()
    {
        // Two calls to "Search" — second one has the matching arg
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", callId: "c1", argsJson: """{"query":"wrong"}""")
            .WithToolCall("Search", callId: "c2", argsJson: """{"query":"paris"}""")
            .BuildAsAdditionalContext();

        var result = await new ToolArgumentMatchesEvaluator("Search", "query", "paris")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-argument-matches:Search.query", true);
    }

    // ── ToolResultContainsEvaluator ──────────────────────────────────────────

    [Fact]
    public async Task ToolResultContains_MatchingResult_ReturnsTrue()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Grep", result: """<grep><match path="src/A.cs" /></grep>""")
            .BuildAsAdditionalContext();

        var result = await new ToolResultContainsEvaluator("Grep", "<match path=")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-result-contains:Grep", true)
            .ShouldBeMarkedAsBuiltIn();
    }

    [Fact]
    public async Task ToolResultContains_MissingText_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Grep", result: """<grep><no_matches /></grep>""")
            .BuildAsAdditionalContext();

        var result = await new ToolResultContainsEvaluator("Grep", "<match path=")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-result-contains:Grep", false);
    }

    [Fact]
    public async Task ToolResultContains_MissingTool_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("ReadFile", result: "content")
            .BuildAsAdditionalContext();

        var result = await new ToolResultContainsEvaluator("Grep", "<match path=")
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-result-contains:Grep", false);
    }

    [Fact]
    public async Task ToolResultContains_NoContext_ReturnsErrorDiagnostic()
    {
        var result = await new ToolResultContainsEvaluator("Grep", "<match path=")
            .EvaluateAsync([], EmptyResponse, additionalContext: null);

        result.ShouldHaveErrorDiagnostic();
        var metric = result.Metrics["tool-result-contains:Grep"] as BooleanMetric;
        metric.Should().NotBeNull();
        metric!.Value.Should().BeNull();
    }

    // ── NoToolsCalledEvaluator ────────────────────────────────────────────────

    [Fact]
    public async Task NoToolsCalled_EmptyToolList_ReturnsTrue()
    {
        var ctx = new TestContextBuilder().BuildAsAdditionalContext();

        var result = await new NoToolsCalledEvaluator()
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("no-tools-called", true);
    }

    [Fact]
    public async Task NoToolsCalled_HasToolCalls_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("SomeTool")
            .BuildAsAdditionalContext();

        var result = await new NoToolsCalledEvaluator()
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("no-tools-called", false);
    }

    // ── ToolCallOrderEvaluator ────────────────────────────────────────────────

    [Fact]
    public async Task ToolCallOrder_ExactOrder_ReturnsTrue()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", callId: "c1")
            .WithToolCall("Fetch", callId: "c2")
            .WithToolCall("Summarize", callId: "c3")
            .BuildAsAdditionalContext();

        var result = await new ToolCallOrderEvaluator(["Search", "Fetch", "Summarize"])
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-order", true);
    }

    [Fact]
    public async Task ToolCallOrder_SubsequenceMatch_ReturnsTrue()
    {
        // Expected is a subsequence of actual — should pass (interspersed extra calls are ok)
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", callId: "c1")
            .WithToolCall("Other", callId: "c2")   // extra tool — not in expected
            .WithToolCall("Summarize", callId: "c3")
            .BuildAsAdditionalContext();

        var result = await new ToolCallOrderEvaluator(["Search", "Summarize"])
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-order", true);
    }

    [Fact]
    public async Task ToolCallOrder_WrongOrder_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Summarize", callId: "c1")
            .WithToolCall("Search", callId: "c2")
            .BuildAsAdditionalContext();

        // Expected: Search → Summarize (but actual: Summarize → Search)
        var result = await new ToolCallOrderEvaluator(["Search", "Summarize"])
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-order", false);
    }

    [Fact]
    public async Task ToolCallOrder_MissingToolInActual_ReturnsFalse()
    {
        var ctx = new TestContextBuilder()
            .WithToolCall("Search", callId: "c1")
            .BuildAsAdditionalContext();

        var result = await new ToolCallOrderEvaluator(["Search", "Fetch"])
            .EvaluateAsync([], EmptyResponse, additionalContext: ctx);

        result.ShouldHaveBooleanMetric("tool-call-order", false);
    }
}
