# ToolGraph evaluation harness

Twenty tasks over a fake order system (`EvalTasks`, `EvalWorld`), run through the real agent pipeline with `execute_tool_graph`
registered, under three configurations: the instructions diagram with the Minimal schema, with the Full schema, and a baseline
without the graph (below). The checks look at
what the fake tools received, the values a plan showed and the final text, never at the plan text, the step ids the model chose, the
exact wording of a message or the plan's status. A direct-call answer passes on its outcome and is counted as "not used the graph".
A failure the task asks to survive (`continue-on-error`) passes whether `onError` was `continue` or a fallback, provided the failing
call was really attempted and the dependent work happened afterwards with the right data.

### The baseline (no graph)

`baseline (no graph)` runs the same 20 tasks with the same fake world and tools, system prompt and model, but ToolGraph is not
configured at all: no `execute_tool_graph` tool, no diagram. The model calls the tools itself (`EvalTask.DirectScript` is the
scripted good direct caller). The outcome checks are identical in every configuration, and a baseline answer that passes them is
a pass: not using the graph is never a failure there. A check that only makes sense with a plan is a task's `GraphOnlyCheck`
(today: `large-result-feeds-step`, "the large result did not reach the model"): judged in the graph configurations, shown as
`n/a (graph-only)` in the baseline. For that task the report also gives the characters (and ~tokens) of the BigReport result that
reached the model in each configuration (0 with a plan, the whole result in the baseline).

Every run, in every configuration, records the same metrics through the same code (`EvalChatClient`): passed, model requests,
direct tool calls (made by the model), step calls (made by a plan's steps), input and output tokens (provider usage when reported,
otherwise the same characters / 4 estimate, marked `~`) and wall time (the model run, including provider waits and retries live).

Offline (always on, no provider): `ToolGraphEvalHarnessTests` and `ToolGraphEvalLiveTests` use scripted or fake models.

## Live run (the owner runs it; it calls the provider and spends tokens)

```
HPD_TOOLGRAPH_EVAL_LIVE=1 HPD_TOOLGRAPH_EVAL_MODEL=<model> GOOGLE_API_KEY=... HPD_TOOLGRAPH_EVAL_OUT=<dir> \
  dotnet test test/HPD-Agent.Tests -f net10.0 --filter LiveRun
```

Run it from `dotnet/HPD-Agent.Framework`. The test project reaches the `google-ai` provider through `HPD-Agent.FFI` (no extra
reference). The client is built by HPD's own provider path (`AgentConfig.WithGoogleAI(model, key)` resolved by
`AgentChatClientResolver`), not by raw HTTP.

| Variable | Meaning |
|---|---|
| `HPD_TOOLGRAPH_EVAL_LIVE` | must be `1`, otherwise the test is skipped |
| `HPD_TOOLGRAPH_EVAL_MODEL` | the model name, e.g. `gemini-2.5-flash`; skipped when missing |
| `GOOGLE_API_KEY` | read when the run starts; skipped when missing; never written to a report, recording or log |
| `HPD_TOOLGRAPH_EVAL_OUT` | output directory (default: the current directory) |
| `HPD_TOOLGRAPH_EVAL_MAX_RPM` | requests per minute to the model (default 25); a Retry-After on a 429 is waited out before the retry |

All 20 tasks run once under each of the three configurations (60 runs) for the chosen model. (Note: `diagram + full schema` is refused at agent build for a real `google-ai` agent; this harness feeds the model through a test client override, so it still sends the full schema to Gemini and the provider may answer with errors, reported as provider failures.) A model gets its own plan correction
round as production gives it: the product's rejection (`invalid_plan` with `corrected`) goes back to it and its next attempt is
the "valid after correction" figure.

Outputs, named by model so two models do not overwrite each other:

- `toolgraph-eval-<model>.md`: `Graph vs baseline` per model (side by side: pass rate, mean and total model requests, direct and
  step tool calls, input, output and total tokens, mean wall time; then one row per task with `*` where the two differ in result,
  requests, tokens or time by more than 25%; the graph-only checks; the size of the large result that reached the model; tasks the
  provider failed on in either configuration are left out of it), then the summary per model and configuration (passed, plan failures, provider failures, used the graph,
  first-try valid, valid after correction, tool-definition tokens, layer waits, input and output tokens), one row per task, `Plan
  mistakes` (rejection codes, most common first, up to three examples each with the plan the model sent), and `Provider failures`.
- `toolgraph-eval-recorded-<model>.json`: the model's turns of every run; a run replays offline with `ReplayModel`.

Tokens are the provider's usage when it reports it; for a request it did not, they are estimated (characters divided by four) and
marked `~`.

### Provider errors

A request that fails with a provider error (HTTP 429 or 5xx, quota, rate limit, a transient network error) is retried at most twice
with a doubling wait (2 s, 4 s). A safety block (an error or the `content_filter` finish reason) is not retried. A task whose
provider still fails is reported as a provider failure (its own count and column, with the error text), not as a plan failure, and
the run goes on with the next task. Any other provider error is recorded the same way without a retry.

### Secrets

The key is passed in memory to the provider and is never stored by the harness. Error texts are scrubbed of the key and of
key-like strings before they are written; a test checks the outputs for a fake key.
