using System.Collections.Immutable;
using System.Text.Json;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolGraph;
using Microsoft.Extensions.AI;
using static HPD.Agent.Tests.Middleware.V2.MiddlewareTestHelpers;

namespace HPD.Agent.Tests.ToolGraph;

/// <summary>Plan validation: repair into corrected, and collapsing recovery into replan_required (048 8.3, 9.3).</summary>
public sealed class ToolGraphPlanValidatorTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);
    private static readonly IReadOnlySet<string> Excluded = new HashSet<string>(ToolGraphPlanChecker.DefaultExcluded, StringComparer.Ordinal) { "Secret" };

    private sealed class FakeActivation(Func<IReadOnlyCollection<string>, IReadOnlyList<ActivationOutcome>> respond) : IToolGraphActivation
    {
        public List<string[]> Calls { get; } = [];

        public Task<IReadOnlyList<ActivationOutcome>> ActivateAsync(IReadOnlyCollection<string> names, CancellationToken cancellationToken)
        {
            Calls.Add([.. names]);
            return Task.FromResult(respond(names));
        }
    }

    private static FakeActivation Activates(string capability = "Hidden") =>
        new(_ => [new ActivationOutcome(capability, ActivationStatus.Activated)]);

    private static FakeActivation Nothing() => new(_ => []);

    private static JsonElement Plan(string steps, string tail = "")
    {
        using var document = JsonDocument.Parse("{\"steps\":[" + steps + "]" + tail + "}");
        return document.RootElement.Clone();
    }

    private static Task<ToolGraphValidation> Validate(string steps, IToolGraphActivation activation, ToolGraphSettings? config = null) =>
        ToolGraphPlanValidator.ValidateAsync(Plan(steps), ToolGraphTestCatalog.Instance, activation, config ?? new ToolGraphSettings(), Excluded, CancellationToken.None);

    // ---- repair ----

    [Fact]
    public async Task ValidPlan_HasNoErrors_NoCorrection_AndNoActivation()
    {
        var activation = Activates();
        using var example = JsonDocument.Parse(ToolGraphPlanSchemaTests.Example);

        var result = await ToolGraphPlanValidator.ValidateAsync(
            example.RootElement.Clone(), ToolGraphTestCatalog.Instance, activation, new ToolGraphSettings(), Excluded, CancellationToken.None);

        Assert.True(result.IsValid);
        Assert.Null(result.Corrected);
        Assert.Empty(result.Repairs);
        Assert.Empty(activation.Calls);
    }

    [Fact]
    public async Task RepairablePlan_IsReturnedAsCorrected_NotAsValid_AndTheCorrectionChecksClean()
    {
        var activation = Activates();
        var result = await Validate("""{"id":"value","tool":"SearchIssues","arguments":{"query":"x"}},{"tool":"AddComment","if":{"value.total":{"gt":1}},"arguments":{"id":{"ref":"value.items.0.id"},"text":"t"}}""", activation);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ToolGraphPlanError.InvalidPlan, error.Code);
        Assert.Contains("tool", error.Hint);
        Assert.Contains("'tool' to 'call'", error.Hint);
        Assert.NotNull(error.Corrected);
        Assert.Equal(result.Corrected!.Value.GetRawText(), error.Corrected!.Value.GetRawText());
        Assert.Contains("value_1", result.Corrected.Value.GetRawText());
        Assert.NotEmpty(result.Repairs);
        // The correction is a valid plan and is the same on the next round (idempotent), but it was not itself accepted.
        Assert.Empty(ToolGraphPlanChecker.Check(result.Corrected.Value, ToolGraphTestCatalog.Instance, new ToolGraphSettings(), Excluded));
        Assert.Empty(activation.Calls);
    }

    [Fact]
    public async Task ArgumentsWrittenWithoutTheToolsOneObject_AreReturnedUnderItsName()
    {
        var result = await Validate(
            """{"call":"Change","args":{"action":"move","id":"a","row":1}},{"id":"m","each":[2,3],"call":"Change","args":{"action":"move","id":"a","row":"${item}"}}""", Nothing());

        var error = Assert.Single(result.Errors);
        Assert.Contains("put the arguments under \"request\"", error.Hint);
        var steps = error.Corrected!.Value.GetProperty("steps");
        Assert.Equal(1, steps[0].GetProperty("args").GetProperty("request").GetProperty("row").GetInt32());
        Assert.Equal("${item}", steps[1].GetProperty("args").GetProperty("request").GetProperty("row").GetString());
        Assert.Empty(ToolGraphPlanChecker.Check(result.Corrected!.Value, ToolGraphTestCatalog.Instance, new ToolGraphSettings(), Excluded));
    }

    [Fact]
    public async Task ArgumentsWithoutTheToolsOneObject_ThatAreAlsoWrong_SayHowTheToolIsCalled()
    {
        var error = Assert.Single((await Validate("""{"call":"Change","args":{"action":"move","id":"a"}}""", Nothing())).Errors);

        Assert.Null(error.Corrected);
        Assert.Equal("steps[0].args", error.Path);
        Assert.Contains("takes one argument, 'request'", error.Message);
        Assert.Contains("\"args\": {\"request\": {...}}", error.Hint);
    }

    [Fact]
    public async Task AnArgumentTheToolDoesNotHave_NamesTheOnesItHas()
    {
        var errors = (await Validate("""{"call":"AddComment","args":{"id":"a","text":"t","body":"b"}}""", Nothing())).Errors;

        Assert.Equal("The arguments of AddComment: id, text.", Assert.Single(errors, static e => e.Path == "steps[0].args.body").Hint);
    }

    [Fact]
    public async Task AListWrittenInEach_IsNeverRewritten()
    {
        // The plan needs a repair ('tool'); the text "open" is also a step id.
        var result = await Validate("""{"id":"open","call":"ListWork"},{"each":["open"],"tool":"GetBuildStatus","args":{"buildId":"${item}"}}""", Nothing());

        Assert.Equal("open", result.Corrected!.Value.GetProperty("steps")[1].GetProperty("each")[0].GetString());
    }

    [Fact]
    public async Task ARepairThatLeavesErrors_OffersNoCorrection_AndReportsTheErrorsOfThePlanAsSent()
    {
        // 'tool' is repairable but the arguments still miss a required field: a correction would not run.
        var result = await Validate("""{"tool":"AddComment","arguments":{"id":"a"}}""", Nothing());

        Assert.False(result.IsValid);
        Assert.Null(result.Corrected);
        Assert.Empty(result.Repairs);
        Assert.All(result.Errors, error => Assert.Null(error.Corrected));
        Assert.Contains(result.Errors, error => error.Code == ToolGraphPlanError.InvalidPlan);
    }

    [Fact]
    public async Task APlanWithErrorsRepairDoesNotKnow_IsReportedUnchanged()
    {
        var result = await Validate("""{"call":"AddComment","args":{"id":"${nope.x}","text":"t"}}""", Nothing());

        Assert.Equal("unknown_step", Assert.Single(result.Errors).Code);
        Assert.Null(result.Corrected);
    }

    // ---- replan_required ----

    [Fact]
    public async Task HiddenTools_AcrossNestedSteps_AreActivatedOnce_AndReplanRequiredIsReturnedAlone()
    {
        var activation = Activates("MathHarness");
        var result = await Validate(
            """
            {"call":"HiddenB"},
            {"id":"open","call":"SearchIssues","args":{"query":"x"}},
            {"steps":[{"call":"HiddenA"},{"choose":[{"when":{"isTrue":[true]},"steps":[{"call":"HiddenB"}]},{"otherwise":true,"steps":[]}]}]},
            {"call":"AddComment","args":{"id":"a","text":"b"},"onError":{"fallback":[{"call":"HiddenC"}]}},
            {"call":"AddComment","args":{"id":"${nope.x}","text":"b"}}
            """, activation);

        Assert.Equal([["HiddenA", "HiddenB", "HiddenC"]], activation.Calls);
        var error = Assert.Single(result.Errors);
        Assert.Equal(ToolGraphPlanError.ReplanRequired, error.Code);
        Assert.Equal("steps", error.Path);
        Assert.Equal(
            ["steps[0]", "steps[2].steps[0]", "steps[2].steps[1].choose[0].steps[0]", "steps[3].onError.fallback[0]"],
            error.AffectedSteps);
        Assert.Equal([new ActivationOutcome("MathHarness", ActivationStatus.Activated)], error.Activations);
        Assert.Contains("MathHarness", error.Message);
        Assert.Contains("Nothing ran", error.Hint);
        Assert.Null(error.Corrected);
        Assert.Null(result.Corrected);
    }

    [Fact]
    public async Task ExcludedNames_NeverActivate_AndAreReportedAsExcluded()
    {
        var activation = Activates();
        // 'Secret' is in the catalog and excluded; 'execute_tool_graph' is excluded, not in a catalog that lacks it.
        var catalog = new OnlyCatalog();
        var result = await ToolGraphPlanValidator.ValidateAsync(
            Plan("""{"call":"execute_tool_graph","args":{}},{"call":"Parent"},{"call":"Secret"}"""),
            catalog, activation, new ToolGraphSettings(), Excluded, CancellationToken.None);

        Assert.Empty(activation.Calls);
        Assert.All(result.Errors, error => Assert.Equal(ToolGraphPlanError.ExcludedTool, error.Code));
        Assert.Equal(3, result.Errors.Count);
    }

    [Fact]
    public async Task ExcludedAndHiddenTogether_ActivateOnlyTheHiddenName()
    {
        var activation = Activates();
        var catalog = new OnlyCatalog();

        var result = await ToolGraphPlanValidator.ValidateAsync(
            Plan("""{"call":"Parent"},{"call":"Hidden"},{"call":"execute_tool_graph"}"""),
            catalog, activation, new ToolGraphSettings(), Excluded, CancellationToken.None);

        Assert.Equal([["Hidden"]], activation.Calls);
        Assert.Equal(ToolGraphPlanError.ReplanRequired, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task UnknownNameThatCannotActivate_StaysUnknownTool()
    {
        var activation = Nothing();

        var result = await Validate("""{"call":"Nope"},{"call":"Nope"},{"call":"AddComment","args":{"id":"a","text":"b"}}""", activation);

        Assert.Equal([["Nope"]], activation.Calls);
        Assert.Equal(["unknown_tool", "unknown_tool"], result.Errors.Select(static e => e.Code));
        Assert.All(result.Errors, error => Assert.Null(error.AffectedSteps));
    }

    [Fact]
    public async Task KnownTools_NeedNoActivation_AndAreCheckedNormally()
    {
        var activation = Activates();

        var result = await Validate("""{"call":"AddComment","args":{"id":"a"}}""", activation);

        Assert.Empty(activation.Calls);
        Assert.Equal("invalid_plan", Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task FailedActivation_IsReported_WithoutReplanRequired()
    {
        var activation = new FakeActivation(_ => [new ActivationOutcome("MathHarness", ActivationStatus.Failed, "activation_denied")]);

        var result = await Validate("""{"call":"Hidden"}""", activation);

        var error = Assert.Single(result.Errors);
        Assert.Equal(ToolGraphPlanError.UnknownTool, error.Code);
        Assert.Contains("MathHarness failed (activation_denied)", error.Hint);
        Assert.Single(activation.Calls);
    }

    [Fact]
    public async Task ActivatedAndFailed_ReportsBothInReplanRequired()
    {
        var activation = new FakeActivation(_ =>
        [
            new ActivationOutcome("MathHarness", ActivationStatus.Activated),
            new ActivationOutcome("Other", ActivationStatus.Failed, "activation_denied"),
        ]);

        var result = await Validate("""{"call":"HiddenA"},{"call":"HiddenB"}""", activation);

        var error = Assert.Single(result.Errors);
        Assert.Equal(ToolGraphPlanError.ReplanRequired, error.Code);
        Assert.Contains("Other (activation_denied)", error.Hint);
        Assert.Equal(2, error.Activations!.Count);
    }

    [Fact]
    public async Task AlreadyActivatedCapability_KeepsTheUnknownToolError_WithANote()
    {
        var activation = new FakeActivation(_ => [new ActivationOutcome("MathHarness", ActivationStatus.AlreadyActive)]);

        var result = await Validate("""{"call":"Hidden"}""", activation);

        var error = Assert.Single(result.Errors);
        Assert.Equal(ToolGraphPlanError.UnknownTool, error.Code);
        Assert.Contains("already activated", error.Hint);
    }

    [Fact]
    public async Task ReplanRequired_ReplacesOtherErrors_EvenForValidIndependentSteps()
    {
        var activation = Activates();

        var result = await Validate("""{"call":"AddComment","args":{"id":"a","text":"b"}},{"call":"Hidden"},{"call":"SetLabels","args":{"id":"a","labels":"x"}}""", activation);

        // Nothing runs, not even the valid step; the type error of the other step is reported with the next plan.
        Assert.Equal(ToolGraphPlanError.ReplanRequired, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public async Task HiddenTool_WrittenWithSynonymKeys_IsRecoveredThroughTheRepairedPlan()
    {
        var activation = Activates();

        var result = await Validate("""{"tool":"Hidden"}""", activation);

        Assert.Equal([["Hidden"]], activation.Calls);
        Assert.Equal(ToolGraphPlanError.ReplanRequired, Assert.Single(result.Errors).Code);
        Assert.Null(result.Corrected);
    }

    private sealed class OnlyCatalog : IToolGraphCatalog
    {
        public AIFunction? Find(string name) => name == "Secret" ? ToolGraphTestCatalog.Instance.Find(name) : null;
    }

    // ---- the real activation path ----

    [Fact]
    public async Task RealActivation_HiddenToolReplans_ThenTheNextTurnSeesTheTool()
    {
        var members = new[] { "Add", "Subtract" }.Select(name =>
            CollapsedToolHarnessTestHelper.CreateToolHarnessMemberFunction(
                name, $"{name} function", (_, _) => Task.FromResult<object?>($"{name} result"), "MathHarness")).ToArray();
        var container = CollapsedToolHarnessTestHelper.CreateContainerFunction("MathHarness", "Math", members);
        var middleware = new ContainerMiddleware([container, .. members], ImmutableHashSet<string>.Empty,
            config: new CollapsingSettings { Enabled = true });
        var coordinator = new InvocationCoordinator(
            new FunctionExecutionCore(new AgentMiddlewarePipeline([middleware])),
            agenticLoopConfig: new AgenticLoopConfig { MaxParallelFunctions = 2 });
        var context = CreateAgentContext();
        var results = new List<ToolGraphValidation>();
        var outer = ContextTool("Outer", async body =>
        {
            var scope = body.BodyInvocations!;
            var catalog = new BodyToolGraphCatalog(scope);
            var activation = new BodyToolGraphActivation(scope);
            for (var attempt = 0; attempt < 2; attempt++)
                results.Add(await ToolGraphPlanValidator.ValidateAsync(
                    Plan("""{"id":"a","call":"Add"},{"call":"Subtract","after":["a"]}"""),
                    catalog, activation, new ToolGraphSettings(), Excluded, CancellationToken.None));
        });

        // Turn one: the members are hidden behind the collapsed capability.
        await coordinator.ExecuteGroupAsync(
            Group("Outer"), new ChatOptions { Tools = [outer, container] }, new AgentRunConfig(), context, CancellationToken.None).WaitAsync(Limit);

        var first = Assert.Single(results[0].Errors);
        Assert.Equal(ToolGraphPlanError.ReplanRequired, first.Code);
        Assert.Equal(["steps[0]", "steps[1]"], first.AffectedSteps);
        Assert.Equal([new ActivationOutcome("MathHarness", ActivationStatus.Activated)], first.Activations);
        // The tool list of this call does not change: the same plan is unknown again, noting the earlier activation.
        var again = Assert.Single(results[1].Errors, error => error.Code == ToolGraphPlanError.UnknownTool && error.Path == "steps[0].call");
        Assert.Contains("already activated", again.Hint);

        // Turn two: the revealed tools are in the tool list, and the plan checks clean.
        results.Clear();
        var revealed = new ChatOptions { Tools = [outer, container, .. members] };
        await coordinator.ExecuteGroupAsync(Group("Outer"), revealed, new AgentRunConfig(), context, CancellationToken.None).WaitAsync(Limit);

        Assert.All(results, result => Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(static e => e.Code + " " + e.Message))));
    }

    private static AIFunction ContextTool(string name, Func<FunctionExecutionContext, Task> body) =>
        HPDAIFunctionFactory.Create(
            async (_, context, _) =>
            {
                await body(context);
                return (object?)$"{name} result";
            },
            new HPDAIFunctionFactoryOptions { Name = name });

    private static InvocationGroup Group(string name) =>
        InvocationGroup.ForModelCalls(
            [FunctionExecutionCore.NormalizeProviderFunctionCall(new FunctionCallContent("call-" + name, name, new Dictionary<string, object?>()))],
            "execution-1");
}
