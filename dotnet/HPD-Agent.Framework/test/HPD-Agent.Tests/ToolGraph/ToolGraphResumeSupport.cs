using System.Collections.Concurrent;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.ToolGraph;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Core.Journal;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>
/// A durable plan whose process a test can stop and start again: the store (journals and the plan's ledger) is the disk; every life gets a new
/// runtime and a new fake scope, while the tools' own record of what really ran (<see cref="Executions"/>) survives like the outside world does.
/// A life ends when the test cancels its <c>crash</c> token: the run stops at once and leaves the journals as they are, like a process that died.
/// </summary>
internal sealed class DurablePlan
{
    public const string Operation = "op-1";

    public IGraphJournalStore Store { get; } = new InMemoryGraphJournalStore();

    /// <summary>What the tools really did, in order: <c>Tool:id</c> (or <c>Tool</c>) for each body that ran.</summary>
    public ConcurrentQueue<string> Executions { get; } = new();

    public int Count(string execution) => Executions.Count(e => e == execution);

    public static string Key(FunctionCallContent call) =>
        call.Arguments is { } args && args.ContainsKey("id") ? $"{call.Name}:{PlanRun.Text(call, "id")}"
        : call.Arguments is { } more && more.ContainsKey("buildId") ? $"{call.Name}:{PlanRun.Text(call, "buildId")}"
        : call.Name;

    /// <summary>The tools answer as <see cref="PlanRun.Default"/>, after counting the body and running <paramref name="before"/> (a gate a test holds a call at).</summary>
    public Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> Answer(
        Func<FunctionCallContent, CancellationToken, Task>? before = null, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>>? answer = null) =>
        async (call, token) =>
        {
            Executions.Enqueue(Key(call));
            if (before is not null)
                await before(call, token);
            return await (answer ?? PlanRun.Default)(call, token);
        };

    public async Task<ToolGraphRunResult> StartAsync(
        string steps, Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer, string tail = "",
        CancellationToken crash = default, ToolGraphSettings? config = null, Action<FakePlanScope>? scope = null, string operation = Operation,
        CancellationToken cancellationToken = default)
    {
        config ??= new ToolGraphSettings();
        var plan = ToolGraphCompilerHarness.Plan(steps, tail);
        var errors = ToolGraphPlanChecker.Check(plan, ToolGraphCompilerCatalog.Instance, config, ToolGraphPlanChecker.DefaultExcluded);
        Assert.True(errors.Count == 0, string.Join("; ", errors.Select(static e => $"{e.Path}: {e.Message}")));
        var ledger = await ToolGraphPlanLedger.CreateAsync(Store, new ToolGraphPlanRecord
        {
            OperationId = operation,
            PlanId = "plan-1",
            Plan = plan.GetRawText(),
            Policy = ToolGraphPlanRecord.WritePolicy(config),
            StartedAt = DateTimeOffset.UtcNow,
            FunctionName = ToolGraphTool.Name,
            InvocationId = "inv-1",
            IdentityExecutionId = "exec-1",
            GroupId = "group-1"
        }, ownerKey: "thread-1");
        var fake = new FakePlanScope(answer);
        scope?.Invoke(fake);
        LastScope = fake;
        LastLedger = ledger;
        return await ToolGraphRun.RunAsync(plan, ToolGraphCompilerCatalog.Instance, fake, new ToolGraphRunOptions
        {
            Compile = new ToolGraphCompileOptions { Config = config },
            PlanId = "plan-1",
            Durable = new ToolGraphDurability { Store = Store, Ledger = ledger, OwnerKey = "thread-1", Abandon = crash },
            Time = Time
        }, cancellationToken);
    }

    /// <summary>Another life: the plan is read from its record and the journals, and carried on.</summary>
    public async Task<ToolGraphRunResult> ResumeAsync(
        Func<FunctionCallContent, CancellationToken, Task<ToolInvocationResult>> answer, CancellationToken crash = default,
        Action<FakePlanScope>? scope = null, string operation = Operation, CancellationToken cancellationToken = default)
    {
        var ledger = await ToolGraphPlanLedger.OpenAsync(Store, operation) ?? throw new InvalidOperationException("The plan has no record.");
        Assert.False(ledger.Ended);
        var fake = new FakePlanScope(answer);
        scope?.Invoke(fake);
        LastScope = fake;
        return await ToolGraphRun.ResumeAsync(ToolGraphCompilerCatalog.Instance, fake, new ToolGraphRunOptions
        {
            Compile = new ToolGraphCompileOptions { Config = ledger.Record.ReadPolicy() },
            PlanId = ledger.Record.PlanId,
            Durable = new ToolGraphDurability { Store = Store, Ledger = ledger, OwnerKey = "thread-1", Abandon = crash },
            Time = Time
        }, cancellationToken);
    }

    public FakePlanScope? LastScope { get; private set; }

    /// <summary>The ledger the first life of the last plan started wrote to.</summary>
    public ToolGraphPlanLedger? LastLedger { get; private set; }

    /// <summary>The clock of the plan's deadline in every life; the system's when null.</summary>
    public TimeProvider? Time { get; init; }

    /// <summary>Holds a call until the test lets it go, and tells the test it is in.</summary>
    public sealed class Hold
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => _entered.Task;
        public void Release() => _release.TrySetResult();

        public Task Wait(CancellationToken token)
        {
            _entered.TrySetResult();
            return _release.Task.WaitAsync(token);
        }
    }

    /// <summary>Waits until the hold is entered; a run that ends first is a failed test, with its result.</summary>
    public static async Task Held(Hold hold, Task<ToolGraphRunResult> run)
    {
        var done = await Task.WhenAny(hold.Entered, run).WaitAsync(TimeSpan.FromSeconds(30));
        if (done == run)
            Assert.Fail("The run ended before the call was held: " + (await run).ToJson().GetRawText());
    }

    public static async Task<T> Within<T>(Task<T> task, int seconds = 60) => await task.WaitAsync(TimeSpan.FromSeconds(seconds));
}
