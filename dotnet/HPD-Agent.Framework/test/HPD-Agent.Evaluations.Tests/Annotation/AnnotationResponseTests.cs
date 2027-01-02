// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using FluentAssertions;
using HPD.Agent;
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Annotation;
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Storage;
using HPD.Agent.Evaluations.Tests.Integration;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI.Evaluation;

namespace HPD.Agent.Evaluations.Tests.Annotation;

public sealed class AnnotationResponseTests
{
    [Fact]
    public async Task SendAnnotationResponse_CompletesAgentCoordinatorWait()
    {
        var agent = await BuildAgentAsync();
        var wait = agent.EventCoordinator.RequestAsync<AnnotationRequestedEvent, AnnotationResponseEvent>(
            new AnnotationRequestedEvent
            {
                AnnotationId = "annotation-123",
                SessionId = "session-1",
                ThreadId = "thread-1",
                MessageTurnId = "turn-1",
                TriggerCheckId = "test",
                TriggerScore = 0.5,
            },
            TimeSpan.FromSeconds(1),
            CancellationToken.None);

        await agent.SendAnnotationResponseAsync(
            "annotation-123",
            reviewerId: "reviewer-1",
            label: "pass",
            score: 1.0,
            comment: "Looks good.");

        var response = await wait;

        response.AnnotationId.Should().Be("annotation-123");
        response.ReviewerId.Should().Be("reviewer-1");
        response.Label.Should().Be("pass");
        response.Score.Should().Be(1.0);
        response.Comment.Should().Be("Looks good.");
    }

    [Fact]
    public void HumanAnnotation_HasTheScoreAndWhoGaveIt()
    {
        var response = new AnnotationResponseEvent
        {
            AnnotationId = "annotation-123",
            ReviewerId = "reviewer-1",
            Label = "pass",
            Score = 1.0,
            Comment = "Human verified.",
        };
        var metric = LiveEvaluationMiddleware.BuildHumanAnnotation(
            response.AnnotationId,
            "task-success",
            response);

        metric.Should().BeOfType<NumericMetric>().Which.Value.Should().Be(1.0);
        metric.Metadata.Should().Contain("reviewer-id", "reviewer-1");
    }

    [Fact]
    public void HumanAnnotationResult_UsesBooleanMetricWhenLabelIsBoolean()
    {
        var metric = LiveEvaluationMiddleware.BuildHumanAnnotation(
            "annotation-123",
            "Approved",
            new AnnotationResponseEvent
            {
                AnnotationId = "annotation-123",
                ReviewerId = "reviewer-1",
                Label = "true",
            });

        metric.Should().BeOfType<BooleanMetric>()
            .Which.Value.Should().BeTrue();
    }

    private static async Task<AgentRuntime> BuildAgentAsync()
    {
        var config = new AgentConfig
        {
            Name = "AnnotationResponseTestAgent",
            SystemInstructions = "You are a test agent.",
        }.WithChatClient(new StubChatClient());

        return await new AgentRuntimeBuilder()
            .WithEventComposition(AgentEventComposition.Create([
                CoreAgentEventModule.Fragment,
                HPD_Agent_EvaluationsGeneratedAgentEventModule.Fragment
            ]))
            .AddAgent(config.Name, config)
            .BuildAsync(CancellationToken.None);
    }
}
