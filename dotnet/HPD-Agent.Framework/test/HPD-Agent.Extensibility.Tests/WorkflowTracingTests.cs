using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Agent;
using HPD.Agent.Workflows;

namespace HPD.Agent.Extensibility.Tests;

public sealed class WorkflowTracingTests
{
    [Fact]
    public async Task ARunIsOneSpanWithASpanForEachNode()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == WorkflowTracing.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = spans.Enqueue
        };
        ActivitySource.AddActivityListener(listener);
        await using var runtime = await new AgentRuntimeBuilder()
            .WithEventApplicationIdentity(typeof(WorkflowTracingTests).Assembly.GetName().Name!)
            .AddAgent("writer", new AgentConfig { Name = "writer" }.WithChatClient(new EchoClient(_ => "ok")), isDefault: true)
            .AddWorkflow("traced", AgentWorkflow.Create("traced")
                .AddAgent("write", "writer")
                .AddAgent("check", "writer")
                .Start("write")
                .From("write").To("check").Done())
            .BuildAsync();
        using var tracing = new WorkflowTracing();
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = runtime.Subscribe<AgentEvent>(evt =>
        {
            tracing.Observe(evt);
            if (evt is WorkflowCompletedEvent)
                done.TrySetResult();
        });

        var result = await runtime.RunWorkflowAsync("traced", "go").Completion;
        await done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var mine = spans.Where(span => (string?)span.GetTagItem("workflow.run") == result.RunId).ToList();
        var run = Assert.Single(mine, span => span.DisplayName == "workflow traced");
        Assert.Equal(
            ["node check", "node write"],
            mine.Where(span => span.ParentSpanId == run.SpanId).Select(span => span.DisplayName).Order());
        Assert.All(mine, span => Assert.Equal(ActivityStatusCode.Ok, span.Status));
    }
}
