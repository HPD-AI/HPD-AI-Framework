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
- No sensitivity labels, no notice channel, no result-policy / model-projection hooks, no `replan_required`.

## Phases (each lands green)

**Phase 1 - coordinator, Group, lane, identity (048 step 1).**
1a. `InvocationCoordinator` (internal first; public group entry point surface kept minimal) owning phases 1-7. `Agent` single/parallel paths and `AgentRuntimeFunctionExecutor` delegate. `InvocationGroup` + `InvocationIdentity` types. Body concurrency budget owned by the invocation scope.
1b. Remove `BeforeParallelBatch*`; add `BeforeFunctionContext.Group`; `PermissionMiddleware` authorizes in `BeforeFunctionAsync` and loses its batch cache; harness middleware stops forwarding. Update tests and docs.
1c (landed, see status below). Serialized lane per `AgentContext` invocation scope with re-entry diagnostic; move client tool dispatch from admission to body execution; coordinator-only child `FunctionExecutionContext` factory; replace `IRuntimeFunctionExecutor` consumers with scoped invocation.
1d. Catalog capture and `replan_required` hooks (activation capability recovery) at the coordinator level.

**Phase 2 - completion and notices (step 2).** Owner decision: no new middleware hooks and no migration of iteration-level middleware. Policy stays in the existing `AfterFunctionAsync`; `AfterFunctionContext` carries the group, identity and completed-sibling view; notices are added with `AddNotice` (2a, landed). Iteration-level middleware keeps seeing only the calls the model made; per-function middleware sees every call.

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

- Runtime callers (`RuntimeToolInvocationScope.SubmitGroupAsync`) run their calls strictly sequentially in submission order, each as a single-call coordinator group that completes (admit, body, complete) before the next starts. They no longer form one ModelBatch group; concurrency for runtime callers is deferred. Nested groups submitted from a body keep group semantics. A replan result ends a runtime submission like an interrupting call.
- Body-facing handle: `FunctionExecutionContext.Invocations` (public `IToolInvocationScope`, implemented by internal `BodyInvocationScope`). Submissions run through the same coordinator, lane and body budget as the turn (the body lends its permit), are parented to the call (`InvocationIdentity.ParentInvocationId`, `InvocationGroupView.ParentInvocation`), form a `PlanLayer` (or `Single`) group and resolve names against the call's captured catalog. After the call's body returns the handle throws `InvocationScopeClosedException` (`invocation_scope_closed`). Contexts without a live call (tests, operation projections) carry a handle that is always closed.
- `IToolInvocationScope.SubmitGroupAsync` now returns `InvocationGroupResult` (an `IReadOnlyList<ToolInvocationResult>` plus `ReplanRequired`). `ToolInvocationResult` gained `Identity`.
- Catalog capture: `InvocationCatalog` is captured once per submission (`FunctionExecutionCore.CaptureCatalog`, i.e. `BuildMergedMap(options.Tools)`) and is the only resolution authority (`PrepareFunction` takes it; the `ChatOptions` overload only captures one). Revocation hook: `InvocationScope.RevokeCatalogEntries(names)` revokes every catalog of a running submission; a revoked call is never admitted and never started (`UnknownTarget("catalog_revoked")`).
- Collapsing recovery for groups with a parent: `ContainerMiddleware.PlanExpansion` (extracted, shared with `BeforeToolExecutionAsync`, whose behavior is unchanged) plans expansions; `ActivateContainerAsync` performs each deduplicated activation through the ordinary lifecycle (`ToolHarnessExecutionMiddleware.ActivateAndCommitExpansionAsync`). A group naming activation capabilities or hidden tools returns `InvocationGroupResult.ReplanRequired` (affected calls plus per-capability `ActivationOutcome`), and every call is a not-run `ShortCircuited("replan_required")` outcome; nothing starts. Group recovery is stricter than model-batch recovery: exact, unambiguous, catalog-consistent names only; no qualified-name or case-insensitive matches; excluded names never expand; already expanded capabilities need no replan; skill activations stay ordinary calls.
- Exclusion set (`InvocationCoordinator` ctor `groupExcludedFunctions` plus built-ins `execute_tool_graph`, `Parent`): groups with a parent reject those names with `InvalidInput("excluded_tool")`. Model batches are unaffected. No host wiring yet.
- Input preparation: calls of groups with a parent are detached, deep-frozen (`JsonElement` clones) and tagged `Canonicalized`, the same as any other reconstructed arguments (owner decision: a plan call is an ordinary tool call with extra information, here the parent link, so permission scopes and every other tool-call rule treat it identically; there is no plan-specific provenance value and no wire change).


## Status: phase 2a landed

- `AfterFunctionContext` carries `Group` (the same `InvocationGroupView` admission saw, positioned at the call), `InvocationIdentity` (same identity as `BeforeFunction`'s `Group.Current.Identity`) and `CompletedInvocations`: a read-only list of the group's calls that already completed, earlier in group order only. Each entry (`CompletedInvocation`) carries identity, call id, name, typed outcome, settlement, the final observable payload and its notices. Denied and not-run siblings appear with their typed outcome even though they have no `AfterFunction` of their own. A hook still changes only its own call. Contexts built outside the coordinator (tests) are a group of one.
- No new hooks, no failure mode. `AfterFunctionAsync` keeps its loose behaviour: the hook may change `Result`, call `SetOutcome`, add notices, or end the execution with `UpdateState(s => s with { IsTerminated = true })` (already usable, nothing new added; the call's result is committed before the loop stops). A throwing hook publishes a `MiddlewareErrorEvent` and execution continues with the value as left.
- Boundaries made explicit in `CompleteFunctionAsync`: raw body result -> `AfterFunction` -> normalization and offloading (`NormalizeResultAsync`) -> model message and `ToolResultPayload` / `ToolCallResultEvent`. Nothing downstream reads the raw result; tests cover redaction reaching no event, payload or model message, and offloading running on the post-hook value.
- Notice channel: `AfterFunctionContext.AddNotice(text, code)`. `InvocationNotice(Invocation, Code, Text, Truncated)` is attributed to the invocation identity. Order is group order, then emission order. Budgets in `InvocationNoticeLimits`: 8 notices / 4096 UTF-8 bytes per invocation, 32 notices / 16384 bytes per group (consumed in group order); text over budget is cut with a ` [truncated]` suffix, and once a budget is spent one `notices_truncated` marker notice (not charged) records the omission. Delivery: notices ride inside the call's own `FunctionResultContent` (provider responses stay individual per call), after the result, as a labelled `[Notices]` section: a string result gets the section appended; structured or multi-part results become a list with a trailing `TextContent`; a null result yields just the section. The outcome result value, `ToolResultPayload.Text/Json/Content` and events keep the unmodified result; notices travel in the separate `ToolResultPayload.Notices` field and on `ToolInvocationResult.Notices`. The thread projector refolds notices when it rebuilds tool messages from events. No sensitivity placeholder yet (Phase 3).
- Not migrated: `ErrorFormattingMiddleware` and `GoalMiddleware` stay in `AfterFunction`. The goal feedback is the call's actual result (the body returns nothing the model should see), so it is a result replacement, not a notice. Error formatting replaces the value, it does not append.
- New public wire/API members: `ToolResultPayload.Notices` (new JSON field, `IReadOnlyList<InvocationNotice>`), `InvocationNotice`, `CompletedInvocation`, `InvocationNoticeLimits`, `ToolInvocationResult.Notices`, `AfterFunctionContext.{Group, InvocationIdentity, CompletedInvocations, Notices, AddNotice}`. Generated clients and the DxAudit api-surface baseline are stale until regenerated.
- Known limit: a tool message rebuilt from events carries the payload value plus folded notices; a future model-projection layer (Phase 3) would need its own persisted field to survive that rebuild.
