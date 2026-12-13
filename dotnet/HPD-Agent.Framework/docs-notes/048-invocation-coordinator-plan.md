# 048 steps 1-3: invocation coordinator, gap analysis and phased plan

Working note for the implementation of proposal 048 section 14, steps 1-3. Not a design document; the design is 048 section 9.

## Where function execution lives today

`src/HPD-Agent/Agent/FunctionExecutionCore.cs` already splits one call into the phases the proposal names:

| Proposal 9.1 phase | Today |
|---|---|
| 1 resolve + freeze input | `PrepareFunctionAsync(admit:false)`: function lookup from `options.Tools`, envelope unwrap, canonical contract bind, action/mode resolution, `AsBeforeFunction` context. Output-tool and unknown-target are immediate outcomes. |
| 2 immediate typed outcomes | `FunctionExecutionPreparation.ImmediateOutcome` |
| 3 serial admission | `AdmitPreparedFunctionAsync` -> `BeforeFunctionAsync` pipeline |
| 4 admission ends execution | open-coded in `Agent.ExecuteInParallelAsync` only (single path just breaks) |
| 5 permission checkpoint | `PermissionStateCheckpoint.SaveAsync`, open-coded in both Agent paths and in the runtime executor path |
| 6 bodies under concurrency | `ExecuteFunctionBodyAsync` + `WrapFunctionCallAsync`; semaphore open-coded in `Agent.ExecuteInParallelAsync` |
| 7 serial completion | `CompleteFunctionAsync` -> `AfterFunctionAsync` |

Three callers each orchestrate those phases themselves: `Agent.ExecuteSequentiallyAsync` (single), `Agent.ExecuteInParallelAsync` (batch, runs `BeforeParallelBatchAsync` between prepare and admit), and `AgentRuntimeFunctionExecutor` (runtime callers; builds a fresh `AgentContext`, calls `ExecuteFunctionAsync` per call in a loop, no group, no concurrency).

Already in place and kept: typed dispositions (`FunctionInvocationOutcome`, `FunctionBodySettlement`), authority-drift verification (`VerifyPreparedAuthority`), per-call grants, `ToolInvocationInfo(CallId, FunctionName, ToolCallIndex)`.

Missing against 048:

- No coordinator type: orchestration is duplicated across three callers.
- `BeforeParallelBatchAsync` / `BeforeParallelBatchContext` / `ParallelFunctionInfo` exist (IAgentMiddleware, TypedContexts, AgentMiddlewarePipeline, AgentContext, ToolHarnessExecutionMiddleware, PermissionMiddleware, tests, V2 docs). `PermissionMiddleware` uses it to pre-authorize and caches per call id.
- No `BeforeFunctionContext.Group`.
- No invocation identity beyond `ToolInvocationInfo`; no group id/order, execution id, parent invocation id.
- No serialized admission/completion lane. `AgentContext.SetMiddlewareExecuting` is a plain boolean.
- Client tool dispatch happens in `ClientToolMiddleware.BeforeFunctionAsync` (admission), so it blocks the serial admission phase.
- `IRuntimeFunctionExecutor` builds an unrelated context. Child `FunctionExecutionContext` is constructed in `InvokePreparedCoreAsync`, not through a coordinator-only factory.
- Body concurrency budget is local to one batch (`MaxParallelFunctions`), not per invocation scope.
- Result mutations: `NormalizeResultAsync` / `ContentRuntime.ProjectAsync` (offload/limits) run after `AfterFunction`; PII, container, goal, coding language-server, circuit breaker and error tracking act on iteration-level `AfterIteration`/`BeforeToolExecution` data.
- No sensitivity labels, no result-policy / model-projection hooks.

## Phases (each lands green)

**Phase 1 - coordinator, Group, lane, identity (048 step 1).**
1a. `InvocationCoordinator` (internal first; public group entry point surface kept minimal) owning phases 1-7. `Agent` single/parallel paths and `AgentRuntimeFunctionExecutor` delegate. `InvocationGroup` + `InvocationIdentity` types. Body concurrency budget owned by the invocation scope.
1b. Remove `BeforeParallelBatch*`; add `BeforeFunctionContext.Group`; `PermissionMiddleware` authorizes in `BeforeFunctionAsync` and loses its batch cache; harness middleware stops forwarding. Update tests and docs.
1c (landed, see status below). Serialized lane per `AgentContext` invocation scope with re-entry diagnostic; move client tool dispatch from admission to body execution; coordinator-only child `FunctionExecutionContext` factory; replace `IRuntimeFunctionExecutor` consumers with scoped invocation.
1d (landed, see status below; its catalog revocation, replan and exclusion parts were removed in the cleanup). Body-facing invocation handle for nested groups.

**Phase 2 - completion (step 2).** Owner decision: no new middleware hooks and no migration of iteration-level middleware. Policy stays in the existing `AfterFunctionAsync`; `AfterFunctionContext` carries the group and identity (2a, landed). The notice channel and completed-sibling view added in 2a were removed in the cleanup. Iteration-level middleware keeps seeing only the calls the model made; per-function middleware sees every call.

**Phase 3 - removed.** Sensitivity labels, propagation, destination policy, declassification and protected permission projections are not part of this work (owner decision; neither Pydantic AI code mode nor Microsoft Agent Framework CodeAct has them).

## Future ToolGraph items (not part of this work)

- `execute_tool_graph` as an action function: `run` plus an `inspect` action that reads a plan's progress from events or the Graph journal. When `inspect` is shown is an open decision to make when the feature is built: (1) only once a background plan exists for the agent, or (2) only when background invocation is available for the function. Narrowing actions per iteration has precedent (Goal tool).
- By default a plan returns only what it selects; 048 section 4.1 currently says a step without `show` returns a bounded summary, which should be revisited.

## Test strategy

The existing suites (`HPD-Agent.Tests`, `Permissions.Tests`, `ActionInvocation.Tests`, `Extensibility.Tests`, `Harness.Coding.Tests`, `ToolHarness.Runtime.Tests`, `AIFunctionContracts.AotSmoke`) are the regression net and must stay green per commit. New tests per 048 section 14 Acceptance > Core and Middleware: Group correctness per kind, set-level decision on first call, no overlapping admission/completion, permission denial before any body, re-entry rejection, typed failures, individual provider responses preserved.

## Status: phase 1a/1b landed

- `InvocationCoordinator` (internal, `Agent/InvocationCoordinator.cs`) owns phases 1-7. `FunctionCallProcessor` (single and parallel model calls) and `AgentRuntimeFunctionExecutor` both submit an `InvocationGroup`; a single call is a group of one. `FunctionExecutionCore` keeps the per-call phases (`PrepareFunction`, `AdmitPreparedFunctionAsync`, `ExecuteFunctionBodyAsync`, `CompleteFunctionAsync`); `ExecuteFunctionAsync` and the `admit` flag are gone.
- `InvocationGroupView` (`BeforeFunctionContext.Group`), `InvocationGroupKind`, `InvocationGroupCall` and `InvocationIdentity` are public (`Middleware/InvocationGroupView.cs`). Identity lives on invocations only; no agent identity on thread records. Plan, step, item and attempt members exist and are unset.
- `BeforeParallelBatchAsync`, `BeforeParallelBatchContext`, `ParallelFunctionInfo`, the pipeline execute/dispatch methods, the `before_parallel_batch` state events and the harness forwarding are removed. `PermissionMiddleware` authorizes in `BeforeFunctionAsync` only.
- Kept: the `after_parallel_batch` state snapshot/changed events, emitted for model batches of two or more calls.
- Deferred to 1c/1d and later: serialized lane, client tool dispatch move, child `FunctionExecutionContext` factory, `replan_required`, result-policy hooks, sensitivity. `test/HPD-Agent.DxAudit/baseline/api-surface.json` was already stale before this phase and still lists the removed hook types; regenerate it with the other drift.

## Status: phase 1c landed

- `InvocationScope` (`Agent/InvocationScope.cs`, internal) is owned by `AgentContext` (`GetInvocationScope`). It holds the serialized lane and the one body budget (`MaxParallelFunctions`, resolved from the coordinator hint, then `AgentConfig.AgenticLoop`, then `ProcessorCount * 4`). The coordinator runs phases 1-5 and phase 7 through the lane and phase 6 under the budget; the lane is never held while a body runs. Lane ownership is detected with an `AsyncLocal`; a nested submission from a hook throws `InvocationLaneReentryException` (`Code` = `invocation_lane_reentry`).
- A body that submits nested work through the coordinator lends its budget permit for the whole submission, so progress at concurrency one holds. A permit is only taken after admission, so nothing waiting for the lane holds one.
- `AgentContext.SetMiddlewareExecuting` is a depth count (no behavior change for balanced callers; an unmatched `false` stays clear).
- Client tool dispatch moved from `ClientToolMiddleware.BeforeFunctionAsync` (now validation only) to `WrapFunctionCallAsync`. Typed non-success client outcomes travel through an internal `FunctionBodyDisposition` on `FunctionRequest`; client augmentations are recorded in the body and committed in `AfterFunctionAsync` (state is only mutated in the serial completion phase). `AfterFunction` hooks and result normalization now also run for client tool calls that the client rejected, failed or timed out.
- `FunctionExecutionContext` has no public or internal constructor; `FunctionExecutionContext.CreateChild` (internal) is the only way to build one. It exposes `InvocationIdentity` (the existing `Invocation` property is the legacy `ToolInvocationInfo`).
- `IRuntimeFunctionExecutor` is replaced by `IToolInvocationScope.SubmitGroupAsync` (registered by the runtime, implemented by `RuntimeToolInvocationScope`), whose submissions share one lane and budget. No consumers existed outside `InvocationCoordinatorTests`.
- Not done: scoped invocation from inside a model-turn body (a body reaching the lane and budget of its own turn's `AgentContext` through `FunctionExecutionContext`) needs a body-facing handle; the runtime capability has its own scope. Planned with the plan tool in 1d/2.

## Status: phase 1d landed

- Runtime callers (`RuntimeToolInvocationScope.SubmitGroupAsync`) run their calls strictly sequentially in submission order, each as a single-call coordinator group that completes (admit, body, complete) before the next starts. They no longer form one ModelBatch group; concurrency for runtime callers is deferred. Nested groups submitted from a body keep group semantics.
- Body-facing handle: `FunctionExecutionContext.Invocations` (public `IToolInvocationScope`, implemented by internal `BodyInvocationScope`). Submissions run through the same coordinator, lane and body budget as the turn (the body lends its permit), are parented to the call (`InvocationIdentity.ParentInvocationId`, `InvocationGroupView.ParentInvocation`), form a `ModelBatch` (or `Single`) group and resolve names against the outer call's tool list (the same `ChatOptions`). After the call's body returns the handle throws `InvocationScopeClosedException` (`invocation_scope_closed`). Contexts without a live call (tests, operation projections) carry a handle that is always closed.
- `IToolInvocationScope.SubmitGroupAsync` returns `IReadOnlyList<ToolInvocationResult>`. `ToolInvocationResult` gained `Identity`.
- (removed in the cleanup) captured catalog, revocation hook and `catalog_revoked`.
- (removed in the cleanup) group `replan_required` recovery, `ContainerMiddleware.PlanExpansion`/`ActivateContainerAsync`, `ReplanRequiredInfo` and related types.
- (removed in the cleanup) exclusion set and `excluded_tool`.
- Input preparation: calls of groups with a parent are detached, deep-frozen (`JsonElement` clones) and tagged `Canonicalized`, the same as any other reconstructed arguments (owner decision: a plan call is an ordinary tool call with extra information, here the parent link, so permission scopes and every other tool-call rule treat it identically; there is no plan-specific provenance value and no wire change).


## Status: phase 2a landed

- `AfterFunctionContext` carries `Group` (the same `InvocationGroupView` admission saw, positioned at the call) and `InvocationIdentity` (same identity as `BeforeFunction`'s `Group.Current.Identity`). A hook changes only its own call. Contexts built outside the coordinator (tests) are a group of one. (`CompletedInvocations` was removed in the cleanup.)
- No new hooks, no failure mode. `AfterFunctionAsync` keeps its loose behaviour: the hook may change `Result`, call `SetOutcome`, or end the execution with `UpdateState(s => s with { IsTerminated = true })` (already usable, nothing new added; the call's result is committed before the loop stops). A throwing hook publishes a `MiddlewareErrorEvent` and execution continues with the value as left.
- Boundaries made explicit in `CompleteFunctionAsync`: raw body result -> `AfterFunction` -> normalization and offloading (`NormalizeResultAsync`) -> model message and `ToolResultPayload` / `ToolCallResultEvent`. Nothing downstream reads the raw result; tests cover redaction reaching no event, payload or model message, and offloading running on the post-hook value.
- (removed in the cleanup) notice channel: `AddNotice`, `InvocationNotice`, budgets, the `[Notices]` folding and `ToolResultPayload.Notices`.
- Not migrated: `ErrorFormattingMiddleware` and `GoalMiddleware` stay in `AfterFunction`. The goal feedback is the call's actual result (the body returns nothing the model should see), so it is a result replacement, not a notice. Error formatting replaces the value, it does not append.
- Public members kept from 2a: `AfterFunctionContext.{Group, InvocationIdentity}`. No wire or persisted shape changed (the `ToolResultPayload.Notices` field was removed again).


## Status: cleanup landed

Principle (owner): a plan call is an ordinary tool call with extra information (a parent link); nothing is shaped around a ToolGraph that does not exist yet; anything without a current consumer is cut. Pre-1.0 cutover, no shims.

- Removed: the notice channel (`AfterFunctionContext.AddNotice/Notices`, `InvocationNotice`, `InvocationNoticeLimits`, budget and collector types, `ToolInvocationResult.Notices`, `ToolResultPayload.Notices` with its JSON registrations, the `[Notices]` folding and the thread projector refolding). Persisted and wire shapes are back to their pre-2a form.
- Removed: `AfterFunctionContext.CompletedInvocations` and `CompletedInvocation`. Kept: `AfterFunctionContext.Group` and `InvocationIdentity`.
- Removed: the catalog revocation hook (`InvocationScope.RevokeCatalogEntries`, `catalog_revoked`) and with it the `InvocationCatalog` type. Name resolution is back to the merged tool map built from `ChatOptions.Tools` (`PrepareFunction(call, options, ...)`); nested submissions from a body resolve against the outer call's options.
- Removed: `InvocationIdentity.PlanId/StepId/ItemId/Attempt`, `InvocationGroupKind.PlanLayer/EachItems` (a nested multi-call group is `ModelBatch`, "calls released together"), the group `replan_required` machinery (`InvocationGroupResult`, `ReplanRequiredInfo`, `ReplanAffectedCall`, `ReplanTargetKind`, `ActivationOutcome`, `ActivationStatus`, the coordinator recovery step), the exclusion set (`groupExcludedFunctions`, `excluded_tool`, built-in names). `ContainerMiddleware` is back to its pre-1d shape (no `PlanExpansion`/`ActivateContainerAsync`).
- `IToolInvocationScope.SubmitGroupAsync` returns the plain `IReadOnlyList<ToolInvocationResult>` again.
- Kept: coordinator, lane, body budget and permit lending, `InvocationGroupView` and `BeforeFunctionContext.Group`, body handle `FunctionExecutionContext.Invocations`, `InvocationLaneReentryException`, `InvocationScopeClosedException`, `FreezeDerivedPlanInput` (nested calls get detached, deep-frozen arguments tagged `Canonicalized`), events built from the value after `AfterFunction`.


## Status: step 6.0 (core prerequisites for ToolGraph) landed

- Read-only declaration: `[AIFunction(ReadOnly = true)]`, per-action `[AIFunctionAction(ReadOnly = ActionReadOnly.*)]`, `HPDAIFunctionFactoryOptions.ReadOnly`, `AIFunctionActionPolicy.ReadOnly`, generator and reflection factory, capability inspection. `FunctionReadOnly.Resolve(function, action)` is the resolver. Idempotent replay does not establish read-only; undeclared and external (MCP) functions change state.
- Body-facing internal view: `FunctionExecutionContext.BodyInvocations` (the live `BodyInvocationScope`, null for contexts without a live call) offers `FindTool(name)` (the outer call's merged tool list, the same `BuildMergedMap` as `PrepareFunction`, returns the `AIFunction`), `ActivateAsync(names)` and an internal `SubmitGroupAsync(kind, calls, planLinks)`.
- Activation: `ContainerMiddleware.PlanExpansion`/`ActivateContainerAsync` are restored from `8e8131cf4` (the model-batch hook is unchanged and uses the same planner). `InvocationCoordinator.ActivateAsync` runs the plan in the invocation lane (so state changes are serialized with admission and completion; the calling body never holds the lane) and activates through `ToolHarnessExecutionMiddleware.ActivateAndCommitExpansionAsync`. Only the expansion and its instructions are committed: no call is recorded as recovered. Outcomes are per capability: activated, already active, failed (`activation_failed`).
- Group kinds `PlanLayer` and `EachItems`; `InvocationIdentity.Plan` (`PlanLink`) is stamped by the coordinator from the internal submit overload. The public `IToolInvocationScope` is unchanged.

## Status: step 6.1 rework (closed operator-keyed conditions)

- Decision: the free-key path-condition contract is dropped (048 4.2, 4.3, 8.3, 10.1). Conditions are one closed keyed union: each one-key case is keyed by an operator (one property per operator, value is the operand array) or by `all`/`any`/`not`/`upstream`/`condition`. The plan schema has no free keys. `{"a.b": v}` shorthand is a plan-checker repair on raw JSON only; it is not a schema or binder concern.
- Removed: `AIOpenKeyAttribute`, `AIOpenKeyOperatorAttribute`, `AIOpenKeyValueAttribute`, `HPDGeneratedToolArgumentBinder.SelectOpenUnionKey`/`ReadOpenKeyEntry`/`SelectOpenKeyOperator`, the open-key analyzer, contract-node, schema, binding-emitter and canonical-twin code, and the codes `open_key_requires_one_key`, `open_key_value_invalid`, `open_key_unknown_operator`, `open_key_reserved_key`.
- Kept (generic): keyed-union recursion and nesting, `AnyOfNode` reporting the branch that failed on more than the JSON kind, canonical-twin round trips, the AOT smoke harness (keyed union, recursion depth, closed operator cases).
- Companion-member rule: a case key plus that case's own companion members (`{"condition":"X","args":{...}}`) is not ambiguous. `SelectUnionKey` counts only case keys, so more than one case key is `ambiguous_union_key` listing the keys, no case key is `missing_union_key` listing the allowed keys, and a case key plus an unrelated key binds to that case and is rejected there as `unknown_property` (the case object is closed, in the generated binder and in the schema alike).
- Operands stay raw `JsonElement` (`[AIJsonValue]`) until the operator registry (Graph 010) exists. No registry or stand-in was built. The generated contract is a list of cases, so host operator cases can be appended at build time without changing the binder or schema machinery.

## Status: step 6.4a (Graph wiring) landed

- `HPD-Agent.csproj` references `HPD-Graph.Abstractions` and `HPD-Graph.Core` (project references under `UsePublishedHpdDependencies != true`, `HPD-Graph.*` package references with `$(HPDGraphVersion)` otherwise: the pattern of `HPD-Agent.Workflows`). No cycle (Graph does not reference HPD-Agent). The Graph source generator is an analyzer reference of the Graph projects and does not flow to HPD-Agent. No new trim or AOT warnings. No `packages.lock.json` exists for HPD-Agent or its dependents (only HPD-Events and Payments have one), so no lock file changed; an unrelated `HPD.Base.Sqlite` lock rewrite from the test runs was reverted. No public API change, so no DxAudit baseline change.
- Facade: `ToolGraph/ToolGraphExpressions.cs` is the only file that reads paths and `${...}` strings. `ToolGraphPath` wraps `ExpressionPath` (`Scope` = first segment, `Segments` = the rest; relative paths use `TryParseRelative`, so a leading `[1]` and the empty path work). `ToolGraphString.TryParse` writes the text as a JSON string, calls `ExpressionJson.Read`, maps `LiteralExpression`/`TextExpression`/`PathExpression`/`ItemExpression` to `Literal`/`Template`/`WholeReference` (an `ItemExpression` is rebuilt as the path `item...`), and maps the `JsonException` whose inner `ExpressionException` carries the code to `invalid_reference`/`invalid_path`. `ToolGraphPath.Append` (writing one segment) stays our own code: Graph has no equivalent. `ToolGraphPath.cs` and `ToolGraphReference.cs` are gone. Existing tests pass unchanged; no behaviour difference found. The 010 string reader, reference collector and boolean-result check replace this one file.
- Reserved names: only `item`, `upstream`, `value`, `literal` (`item` allowed as an `as` name). Operator names (`all`, `count`, `equals`, ...) are ordinary ids and `as` names. `ToolGraphOperators.Comparison` stays as the interim condition list (6.4b replaces it), separate from `IsReservedName`.
- Bare arrays: under the new 010 rule an array operand is a list of expressions and the operator's own array is its argument list. Our repair emits `{"in":["${a.x}",["p","q"]]}` (ToolGraphPlanRepairTests line 76), which is correct under the new rule; nothing in the checker relies on the old rule (operands stay raw JSON until 6.4b/6.4c).
