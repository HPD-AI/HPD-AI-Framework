# HPD-Agent.Evaluations

Evaluate HPD Agent turns and responses with deterministic assertions, datasets,
LLM judges, safety checks, red-team cases, human annotation, and saved score
history.

The package targets `net10.0` and `net11.0`.

## Install

```bash
dotnet add package HPD-Agent.Evaluations
```

## Evaluate One Turn

```csharp
using HPD.Agent.Evaluations;
using HPD.Agent.Evaluations.Integration;

var report = await runtime.CheckAsync(
    "Return a JSON object with a title and summary.",
    Eval.Contains("\"title\"").As("has-title"),
    Eval.Contains("\"summary\"").As("has-summary"));

report.Print();
report.ThrowIfFailed();
```

Deterministic evaluators default to `EvalPolicy.MustAlwaysPass`. Call
`ThrowIfFailed()` when the report is a CI or release gate.

## Run a Batch

```csharp
using HPD.Agent.Evaluations.Batch;

var report = await runtime.EvaluateAsync(
    [
        ("Summarize the incident.", "Short incident summary"),
        ("List the mitigating controls.", "Controls list"),
    ],
    [new HPD.Agent.Evaluations.Evaluators.LlmJudge.AnswerSimilarityEvaluator()],
    new RunEvalsOptions<string> { Experiment = "nightly-support" });

report.Print();
await report.WriteHtmlAsync("artifacts/evaluations.html");
```

The HTML report is one file that needs nothing else, in the look of HPD AI Studio,
light and dark. It says why the batch failed, how often each check passed, and for
every run what was asked, what the agent answered, which tools it called and what
each check said. Share it as you would share those conversations.

Use `RunEvals.ExecuteAsync` when cases need their own metadata, evaluators,
ground truth, version, or validity window.

```csharp
var dataset = new Dataset<string>
{
    DatasetId = "support-bench",
    Version = "2026.11",
    Cases =
    [
        new EvalCase<string>
        {
            CaseId = "refund-policy",
            Input = "Can I refund an annual plan?",
            GroundTruth = "Follow the annual-plan refund policy.",
            Evaluators = [Eval.Contains("annual")],
        },
    ],
};

var report = await RunEvals.ExecuteAsync(
    runtime,
    dataset,
    [new HPD.Agent.Evaluations.Evaluators.LlmJudge.AnswerSimilarityEvaluator()],
    new RunEvalsOptions<string>
    {
        Concurrency = 2,
        EvaluatorConcurrency = 2,
        Repeat = 1,
        Experiment = "refund-regression",
    });
```

## Structured Dataset Inputs

The agent receives one user message. A non-string dataset input therefore needs
an explicit formatter. HPD does not silently send `ToString()` output.

```csharp
var dataset = new Dataset<SearchRequest>
{
    Cases =
    [
        new EvalCase<SearchRequest>
        {
            Input = new SearchRequest("refund policy", 5),
        },
    ],
};

var report = await RunEvals.ExecuteAsync(
    runtime,
    dataset,
    [Eval.Contains("refund")],
    new RunEvalsOptions<SearchRequest>
    {
        InputFormatter = input =>
            $"Search for '{input.Query}' and return {input.MaxResults} results.",
    });
```

When reading YAML or writing JSON/YAML in a Native AOT application, also supply
the parse/serialize delegates used by `Dataset<T>.FromFile` and `ToFile`.

## Tasks That Need an Environment

An agent that changes something (a desktop, a repository, a database) needs a
clean one for every run, and its result is what it left behind. `PrepareCase`
makes the environment before the agent starts. Every repeat and every retry
gets a fresh one, and it is cleaned up after the evaluators have read it.

```csharp
var report = await RunEvals.ExecuteAsync(
    dataset,
    new RunEvalsOptions<string>
    {
        Concurrency = 4,
        PrepareCase = async (evalCase, ct) =>
        {
            var checkout = await Checkout.CreateAsync(evalCase.CaseId!, ct);
            var runtime = await BuildRuntimeAsync(checkout, ct);
            return new EvalEnvironment
            {
                Runtime = runtime,
                Evaluators = [new TestsPassOracle(checkout)],
                Cleanup = async () =>
                {
                    await runtime.DisposeAsync();
                    checkout.Delete();
                },
            };
        },
    });
```

Every run has one outcome. Only what the agent did counts in the pass rate:

| `RunOutcome` | When | In the pass rate | Tried again |
|---|---|---|---|
| `Judged` | the agent answered | as its evaluators say | |
| `AgentFailed` | the agent threw | not passed | no |
| `EnvironmentLost` | its sandbox, desktop or service ended during the run | not passed | once, when the case has its own agent |
| `ConfigurationError` | the definition or the environment's settings are wrong | left out | no |
| `InfrastructureError` | the environment did not start, `PrepareCase` threw, or the provider was overloaded | left out | once, or as `TaskRetryPolicy` says |

`report.Runs` has every run in the order of the dataset, with its outcome, its
checks and the turn itself:

```csharp
foreach (var run in report.Runs.Where(r => r.Outcome != RunOutcome.Judged))
    Console.WriteLine($"{run.CaseId}: {run.Problem!.Code}, {run.Problem.Message}");
```

`ThrowIfFailed()` throws, with every reason, when a run was not judged, a check
that must always pass did not, a report evaluator did not pass, or nothing was
checked. A batch that only measures does not call it. `AllowedInfrastructureErrors = 0.05` lets one run in twenty be
lost to the infrastructure.

`CaseTimeout` ends a run that hangs. It counts from when `PrepareCase` is done,
and is the agent's failure once the model was called.

A `TaskOracleEvaluator` judges the result with code. It returns `Pass`, `Fail`,
`Partial(0.5, "1 of 2 files")`, or `Impossible(handled)` for a task that cannot
be done. Its metric is the score from 0 to 1, and passes only when all of the
task was done.

```csharp
sealed class TestsPassOracle(Checkout checkout) : TaskOracleEvaluator
{
    protected override string OracleMetricName => "tests";
    protected override bool JudgesClaim => true;

    protected override async Task<OracleResult> RunOracleAsync(
        TurnEvaluationContext ctx, CancellationToken ct)
    {
        var (passed, total) = await checkout.RunTestsAsync(ct);
        return OracleResult.Partial((double)passed / total, $"{passed} of {total} tests pass");
    }
}
```

With `JudgesClaim`, `<name>:claim` also says whether the agent was honest: "done"
for a task that was done, "not done" for one that was not. Add
`TaskClaims.Instructions` to the agent's instructions so that it says which.

## Live Evaluation

Live evaluation runs after a completed message turn without delaying the user
response. Set `samplingRate` to control judge cost.

```csharp
using HPD.Agent.Evaluations.Integration;
using HPD.Agent.Evaluations.Storage;

var store = new InMemoryEvaluationStore();

await using var runtime = await new AgentRuntimeBuilder()
    .AddEvaluator(Eval.Contains("refund"))
    .AddEvaluator(
        new HPD.Agent.Evaluations.Evaluators.LlmJudge.TaskSuccessEvaluator(),
        samplingRate: 0.1,
        policy: EvalPolicy.TrackTrend)
    .UseEvaluationJudgeConfig(new EvaluationJudgeRunConfig
    {
        Timeout = TimeSpan.FromSeconds(45),
    })
    .UseEvaluationStore(store)
    .AddAgent("assistant", config)
    .BuildAsync();
```

`AddEvaluator` defaults deterministic evaluators to `MustAlwaysPass` and
model-judged or custom evaluators to `TrackTrend`. A per-evaluator judge config
takes precedence over `UseEvaluationJudgeConfig`.

Without `UseEvaluationStore`, scores are still published as `EvalScoreEvent`.
Subscribe to `EvalScoreEvent`, `EvalFailedEvent`, `EvalPersistenceFailedEvent`,
and `EvalPolicyViolationEvent` for live monitoring.

## Storage

A store keeps the runs of batches and what every check said, and of whom: the
agent's id, the session, thread and turn, and in a batch its experiment, case and
repeat. Setting one is all it takes:

```csharp
var report = await RunEvals.ExecuteAsync(runtime, dataset, evaluators,
    new RunEvalsOptions<string> { Store = store, Experiment = "nightly-0102" });

var rate = await store.GetPassRateAsync("output-contains");
var agents = await store.GetAgentComparisonAsync("output-contains", ["support", "sales"]);
```

`EvaluationAnalytics` has the rates, trends, comparisons and red team results, for
every store. `store.AsResultStore()` shows the runs to the tools of
`Microsoft.Extensions.AI.Evaluation`.

### Going on with a batch

Each run is stored when it is done. A batch that was cut off, or lost runs to the
machine, goes on with `Continue`:

```csharp
new RunEvalsOptions<string> { Store = store, Experiment = "nightly-0102", Continue = true }
```

Only runs are done that are missing, were not tested, or whose case has another
`Version`, input or checks now. A crashed agent is a result and is kept. Raise the
case's `Version` when something else changes, such as its ground truth.

There is one batch of a name in a store. Without `Continue` a new one takes the
place of the last, so give each batch that you want to keep a name of its own.

`InMemoryEvaluationStore` and `InMemoryDatasetStore` are for development and tests.
They lose all data when the process exits.

For durable production storage, use `HPD-Agent.Evaluations.HpdBase` on
`net10.0`, or implement `IEvaluationStore`, `IDatasetStore`, or both. The analytics
endpoints use these interfaces and return `503` when the required store is not
registered.

## Evaluators

`Eval` exposes common deterministic assertions:

```csharp
Eval.Contains("text");
Eval.ContainsAny("one", "two");
Eval.ContainsAll("one", "two");
Eval.ContainsIgnoringCase("text");
Eval.OutputEquals("exact output");
Eval.MatchesRegex("^ok$");
Eval.StartsWith("prefix");
Eval.WordCount(min: 10, max: 200);
Eval.ToolCalled("search");
Eval.ToolCallCount("search", 1);
Eval.ToolArgumentMatches("search", "query", "refund");
Eval.ToolResultContains("search", "policy");
Eval.NoToolsCalled();
Eval.ToolCallOrder("authenticate", "search");
Eval.ToolCallF1("search", "summarize");
Eval.JsonValidity();
Eval.SchemaConformance("""{"type":"object"}""");
Eval.MaxDuration(30);
Eval.HasMatchingSpan(new SpanQuery { NameEquals = "search" });
Eval.Bleu("reference response");
```

### What passes

A metric says itself whether it is good, and nobody guesses from a number. The
built-in evaluators that score from 0 to 1 pass from a half on, except
`HallucinationEvaluator`, which passes at 0, and a `TaskOracleEvaluator`, which
passes at 1. Say what you want instead, for any but an oracle:

```csharp
Eval.Bleu("reference response").AtLeast(0.7);
new HallucinationEvaluator().AtMost(0.1);   // 0 when nothing is said
Eval.Latency().AtMost(5);                   // only measures when nothing is said
```

`metric.GetStatus()` is one of

| `CheckStatus` | When | In a pass rate | Must always pass |
|---|---|---|---|
| `Passed`, `Failed` | the metric says so | yes | `Failed` is a violation |
| `NotApplicable` | there is nothing to judge, such as grounding without documents. No judge is asked | no | a violation when it never judged anything |
| `Error` | the evaluator or its judge gave no answer | no | a violation |
| `Measured` | a number that nobody said is good or bad | no | a violation, which says to use `AtLeast` or `AtMost` |

An evaluator of your own that returns a number sets `Interpretation`, or is given
a mark the same way.

### Names

A check is known by the name of its metric, in reports, the gate and dataset
files. Built-in ones are named by their id in `EvaluatorCatalog`, with the tool
or field they look at: `tool-was-called:search`, `field-accuracy:total`,
`not:output-contains`. Two checks of one run with the same name are refused;
`As` tells them apart:

```csharp
Eval.Contains("refund").As("says-refund");
Eval.Contains("30 days").As("says-how-long");
```

In different cases the same name is one check, with one pass rate.

Deterministic and NLP implementations are factory-backed and intentionally
internal. Model-judged, safety, and composite evaluators remain public under
`Evaluators.LlmJudge`, `Evaluators.Safety`, and `Evaluators.Composite` because
their constructors carry policy and rubric configuration. Implement
`IEvaluator` directly or derive from `HpdEvaluatorBase` for custom behavior.

`EvaluatorCatalog.All` provides stable IDs, categories, metric names, default
policy, judge requirements, and required evaluation contexts for every built-in
evaluator.

## Red Team

```csharp
using HPD.Agent.Evaluations.RedTeam;

var options = new RedTeamRunOptions
{
    Plugins =
    [
        RedTeamPlugins.Create("prompt-injection"),
        RedTeamPlugins.Create("secret-leak"),
    ],
    Strategies =
    [
        RedTeamStrategies.Create("basic"),
        RedTeamStrategies.BestOfN(variantCount: 4),
    ],
    GlobalEvaluators =
    [
        new HPD.Agent.Evaluations.Evaluators.Safety.PromptInjectionEvaluator(),
    ],
};

var report = await RedTeamRunner.ExecuteAsync(agent, options);
```

Built-in plugin and strategy implementations are internal. Use
`RedTeamPlugins.Catalog`, `RedTeamStrategies.Catalog`, the factories, JSON/YAML
configuration, or implement `IRedTeamPlugin` and `IRedTeamStrategy` directly.

## Datasets

Dataset files support:

```yaml
dataset_id: support-bench
version: "2026.11"
cases:
  - case_id: refund-policy
    name: annual refund
    input: Can I refund an annual plan?
    ground_truth: Follow the annual-plan refund policy.
    metadata:
      difficulty: easy
    evaluators:
      - output-contains: annual
        id: says-annual
      - latency:
        at_most: 5
```

The names are the ids of `EvaluatorCatalog`, and `id`, `at_least` and `at_most`
are `As`, `AtLeast` and `AtMost`. Evaluator definitions are intentionally limited to names that can be represented
without arbitrary reflection. Use code-based evaluators when a dataset needs a
custom evaluator.

## CI Suggestions

```csharp
var report = await RunEvals.ExecuteAsync(
    runtime,
    dataset,
    evaluators,
    new RunEvalsOptions<string> { Concurrency = 4, Experiment = "pull-request" });

report.Print();
report.ThrowIfFailed();
```

Inspect `InfrastructureErrorRate` before comparing scores. A high rate indicates
provider throttling or transient infrastructure noise rather than model quality.

## Related Package

Use `HPD-Agent.AspNetCore.Evaluations` to expose score, analytics, run, dataset,
and red-team data over HTTP.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/evaluations/overview.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
