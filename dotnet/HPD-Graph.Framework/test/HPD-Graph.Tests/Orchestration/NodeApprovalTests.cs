using HPD.Graph.Tests.Helpers;
using HPD.Graph.Abstractions.Expressions;
using FluentAssertions;
using HPD.Events.Core;
using HPD.Graph.Abstractions.Events;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;
using HPD.Graph.Core.Validation;
using HPD.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace HPD.Graph.Tests.Orchestration;

public class NodeApprovalTests
{
    private sealed class Step(string name, List<string> ran) : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default)
        {
            lock (ran) ran.Add(name);
            return Task.FromResult<NodeExecutionResult>(NodeExecutionResult.Success.Single(
                new Dictionary<string, object> { ["text"] = name }, TimeSpan.Zero, new NodeExecutionMetadata()));
        }
    }

    private sealed class Approver(Func<NodeApprovalRequest, NodeApprovalDecision> answer) : INodeApprover
    {
        public List<NodeApprovalRequest> Asked { get; } = [];

        public Task<NodeApprovalDecision> RequestAsync(NodeApprovalRequest request, CancellationToken cancellationToken)
        {
            Asked.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static async Task<(List<string> Ran, GraphContext Context)> Run(
        Action<NodeBuilder> configure, Approver approver)
    {
        var ran = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("draft", ran))
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("publish", ran))
            .AddSingleton<INodeApprover>(approver)
            .BuildServiceProvider();
        var graph = new GraphBuilder()
            .WithName("approval")
            .AddHandlerNode("draft", "draft", "draft", configure)
            .AddHandlerNode("publish", "publish", "publish")
            .Start("draft")
            .From("draft").To("publish").Done()
            .Build();
        var context = new GraphContext("run", graph, services);
        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);
        return (ran, context);
    }

    private static Approver Answers(bool approved) => new(_ => new NodeApprovalDecision(approved));

    private static Approver NeverAnswers() => new(_ => throw new TimeoutException());

    [Fact]
    public async Task ApprovedOutputs_LetTheGraphContinue()
    {
        var approver = Answers(true);

        var (ran, _) = await Run(node => node.RequiresApproval("Publish?"), approver);

        ran.Should().Equal("draft", "publish");
        var asked = approver.Asked.Should().ContainSingle().Subject;
        asked.Approval.Message.Should().Be("Publish?");
        asked.Outputs["text"].Should().Be("draft");
    }

    [Fact]
    public async Task RejectedOutputs_SkipWhatDependsOnThem()
    {
        var (ran, context) = await Run(node => node.RequiresApproval(), Answers(false));

        ran.Should().Equal("draft");
        context.Channels["node_result:draft"].Get<NodeExecutionResult>().Should().BeOfType<NodeExecutionResult.Skipped>();
        context.InternalFailedNodes.Should().BeEmpty();
    }

    [Fact]
    public async Task TheConditionDecidesWhetherToAsk()
    {
        var approver = Answers(false);

        var (ran, _) = await Run(node => node.RequiresApproval(
            when: Expr.Op("equals", Expr.P("text"), Expr.V("something else"))), approver);

        approver.Asked.Should().BeEmpty();
        ran.Should().Equal("draft", "publish");
    }

    [Fact]
    public async Task AnUnansweredApproval_FailsOrApprovesAsChosen()
    {
        var failing = async () => await Run(
            node => node.RequiresApproval(timeout: TimeSpan.FromSeconds(1)), NeverAnswers());
        await failing.Should().ThrowAsync<GraphExecutionException>().WithMessage("*not answered*");

        var (ran, _) = await Run(
            node => node.RequiresApproval(timeout: TimeSpan.FromSeconds(1), onTimeout: ApprovalTimeoutAction.Approve),
            NeverAnswers());
        ran.Should().Equal("draft", "publish");
    }

    [Fact]
    public async Task WithoutAnApprover_TheEventCoordinatorIsAsked()
    {
        var ran = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("draft", ran))
            .BuildServiceProvider();
        var graph = new GraphBuilder()
            .WithName("approval")
            .AddHandlerNode("draft", "draft", "draft", node => node.RequiresApproval())
            .Start("draft")
            .Build();
        using var coordinator = new EventCoordinator();
        var context = new GraphContext("run", graph, services) { EventCoordinator = coordinator };

        var running = new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);
        NodeApprovalRequestEvent? request = null;
        for (var i = 0; i < 100 && request is null; i++)
        {
            await Task.Delay(50);
            request = coordinator.GetPendingRequests().Select(pending => pending.Request)
                .OfType<NodeApprovalRequestEvent>().FirstOrDefault();
        }

        request.Should().NotBeNull();
        running.IsCompleted.Should().BeFalse();
        coordinator.Respond(request!.RequestId, new NodeApprovalResponseEvent
        {
            RequestId = request.RequestId,
            SourceName = "test",
            Approved = true
        });
        await running.WaitAsync(TimeSpan.FromSeconds(30));

        context.Channels["node_result:draft"].Get<NodeExecutionResult>().Should().BeOfType<NodeExecutionResult.Success>();
    }

    [Fact]
    public async Task RejectingALaterLoopPass_StopsTheLoopThere()
    {
        var ran = new List<string>();
        var services = new ServiceCollection()
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("draft", ran))
            .AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("review", ran))
            .AddSingleton<INodeApprover>(new Approver(_ => new NodeApprovalDecision(ran.Count(name => name == "draft") == 1)))
            .BuildServiceProvider();
        var graph = new GraphBuilder()
            .WithName("loop")
            .AddHandlerNode("draft", "draft", "draft", node => node.RequiresApproval())
            .AddHandlerNode("review", "review", "review")
            .Start("draft")
            .Output("draft")
            .From("draft").To("review").Done()
            .From("review").To("draft").WhenEquals("text", "review").Done()
            .Build();

        await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(new GraphContext("run", graph, services));

        ran.Should().Equal("draft", "review", "draft");
    }

    [Fact]
    public void AnApprovalIsSavedWithTheGraph()
    {
        var config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: a
            name: a
            start: [draft]
            nodes:
              draft:
                handler: draft
                approval:
                  message: Publish?
                  timeout: "00:05:00"
                  onTimeout: Approve
                  when: { equals: [ { path: text }, draft ] }
              plain:
                handler: publish
                approval: {}
            edges:
              - { from: draft, to: plain }
            """,
            HpdConfigFormat.Yaml)!;

        var text = GraphConfigSerializer.SerializeConfig(config, HpdConfigFormat.Json);
        var read = GraphConfigSerializer.DeserializeConfig(text, HpdConfigFormat.Json)!;
        var graph = new HPD.Graph.Core.Config.GraphConfigCompiler().Compile(read);

        var approval = graph.GetNode("draft")!.Approval!;
        approval.Message.Should().Be("Publish?");
        approval.Timeout.Should().Be(TimeSpan.FromMinutes(5));
        approval.OnTimeout.Should().Be(ApprovalTimeoutAction.Approve);
        ((OperatorExpression)approval.When!).Arguments[0].Should().Be(Expression.Path("text"));
        graph.GetNode("plain")!.Approval.Should().Be(new NodeApproval());
        GraphValidator.Validate(graph).Errors.Should().BeEmpty();
    }
}
