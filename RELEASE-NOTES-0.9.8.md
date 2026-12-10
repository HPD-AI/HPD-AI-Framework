# HPD-Agent 0.9.8

HPD-Agent 0.9.8 continues pre-1.0 development. It changes the public API, the hosted HTTP API, the generated clients, and saved formats. No removal or rename has an alias, shim, or migration tool. See the changelog for the full lists.

## Highlights

- The runtime and its agents are separate. `AgentRuntime`, built by `AgentRuntimeBuilder`, runs every agent; an agent is an `AgentConfig` registered with `AddAgent`.
- Threads belong to no agent. A run names its agent or runs the default agent. Runs on a busy thread join the running turn, queue, interrupt, or are refused (`WhenBusy`), and report their `AgentAdmission`.
- Runtime channels connect a platform conversation to the runtime. All bot adapters run on them and can show and answer every request and stop a turn.
- `HPD-Agent.Voice` answers phone and browser calls (WebRTC, SIP, Twilio, LiveKit) with an agent, on chat or realtime models, with barge-in, spoken approvals, greetings, transfer, bridging, and recording.
- Workflows run on the agent runtime and can be stored, resumed, queued, and served over HTTP. HPD-Graph has one document format, new conditions, and node approvals.
- HPD-RealtimeMedia is a managed call stack for WebRTC, SIP, Twilio Media Streams, and LiveKit.
- `runtime.Observe` reads a session, or a thread and its descendants, from a cursor and then live.
- Tool harnesses and middleware receive configuration through `IConfig<T>`, and global middleware takes per-run overrides.
- Missing clients, models, local model paths, credentials, and provider configuration produce structured setup diagnostics (`ClientSetupDiagnostic`, `MessageTurnErrorEvent.ClientSetup`) instead of English-only errors.
- Agent Studio adds a chat with model settings and usage, and provider setup. Studio packages follow a separate release path.

## Breaking changes and migration

**Start with empty session stores.** Stores written by 0.9.7 cannot be read: thread events no longer accept removed fields, subagent policies and the journal generation are gone. Saved HPD-Graph graphs in the old format and threads that called a `[MultiAgent]` tool no longer load. Bot conversations start over because their keys changed.

1. **Build a runtime instead of an agent.** Replace `new AgentBuilder()` with `new AgentConfig()` and keep the agent's `With...` calls on it. Move stores, secrets, logging, events, shared middleware, `WithPermissions`, and `WithSandbox` to `new AgentRuntimeBuilder()`, register the agent with `AddAgent(id, config)`, and call `BuildAsync()`. Use `runtime.Agents` for definitions, `runtime.Executions` for executions, and `runtime.SessionStore` for session data.
2. **Update run calls.** `RunAsync(AgentInputEvent)` returns an `AgentRun`; await it for the result, or read `run.Started` for its `AgentAdmission`. Answer requests and cancel work with `RespondInputEvent` and `CancelInputEvent`. Drop `UserMessagesInputEvent.Delivery`. Use `Subscribe<T>` for handlers and inboxes and `runtime.Observe` for routed reads.
3. **Name agents on runs, not threads.** Pass `agentId` on each run that should not use the default agent. Send input to a subagent's agent and thread like any other agent.
4. **Update hosting.** Replace `AddHPDAgentHost` with `AddHPDAgentRuntime(name, runtime => ...)` and `MapHPDAgentHostApi` with `MapHPDAgent`. Hosted routes move to `/sessions/{s}/threads/{t}/...`, `POST /inputs` returns `{ admission, result }`, and `/event-catalog` and `/input-catalog` become `/composition/events` and `/composition/inputs`. Regenerate clients.
5. **Move component configuration to `IConfig<T>`.** Rename the harness configuration types (`IHarnessConfig<T>` to `IConfig<T>`, `HarnessRunSettingAttribute` to `RunOverridableAttribute`, and the others listed in the changelog) and configure middleware with `WithMiddleware<M>(config)`.
6. **Replace multi-agent workflows.** Reference `HPD-Agent.Workflows`, register workflows with `AddWorkflow`, run them with `runtime.RunWorkflowAsync`, return `GraphBuilder`, `GraphConfig`, or `WorkflowRef` from `[Workflow]` methods, rewrite workflow files in the HPD-Graph format, and map `MapHPDWorkflowApi`.
7. **Replace `HPD-Agent.Audio`.** Reference `HPD-Agent.Voice`, move `audio` settings to `voice` (`VoiceConfig`, `WithVoice`), and answer calls with `AddVoice` and a route (`AddWebRtcCalls`, `AddSipCalls`, `AddTwilioCalls`, `AddLiveKitCalls`) or `AddVoiceCalls` and `MapVoiceCalls` in ASP.NET Core. Read clients with `AgentClientSet.Get...Async` or `runtime.AcquireClientsAsync`.
8. **Set the transport explicitly.** `AgentModelTransportMode.Auto` is removed. Set `Realtime` with `WithTransport` or `WithDefaultTransport` for realtime agents; JSON uses `"chat"` or `"realtime"`.
9. **Update bot configuration.** Replace `AgentId` with `Binding` or `Route`, and `StreamingDebounceMs` with `BotStreamingOptions.EditInterval`.
10. **Check removed settings.** Continuation prompts are gone (the iteration limit ends a turn; raise it with `WithMaxFunctionCallTurns`), as are hard compaction, provider background responses, the agent control hooks, and the run sandbox capability settings (offer access levels as workspaces instead).
11. **Name authentication with a run endpoint.** A run (or a caller's subagent run selection) that sets `endpoint` or `providerConfig` for a client without naming its own authentication now fails with `RunEndpointRequiresAuthentication` or `RunProviderConfigRequiresAuthentication`, so configured credentials are never sent elsewhere. Move the endpoint to the agent, a profile, or the subagent's definition, or name authentication in the run.
12. **Approve on the host, not in the caller's run settings.** HTTP inputs and workflow runs whose run settings auto-approve or switch off a tool's permission check are now refused with `RunSecurityLooseningNotAllowed`. Set those in application code, or register an `IRunSecurityLooseningAuthorizer` to accept them from your callers.
13. **Custom stores** implement `ISessionStore.ListExecutionStartsAsync` and `RecordInputReceiptAsync`, `IAgentStore.CreateAsync`, and, for graph stores, the new `IGraphDefinitionStore` members.

## New packages

- `HPD-Agent.Voice`, `HPD-Agent.Voice.AspNetCore`
- `HPD-Agent.Workflows`, `HPD-Agent.Workflows.AspNetCore`, `HPD-Agent.Workflows.HpdBase`
- `HPD-Agent.Providers.Audio.SmartTurn`
- `HPD-RealtimeMedia`, `HPD-RealtimeMedia.AspNetCore`, `HPD-RealtimeMedia.Hosting`
- `HPD-Audio.Sip`, `.Rtp`, `.Calls`, `.Bridging`, `.Carriers`, `.Carriers.Twilio`, `.LiveKit`, `.Resampling`, `.TurnDetection`, `.TurnDetection.SmartTurn`, `.VoiceActivity`, `.VoiceActivity.Silero`, `.Codecs.Opus.Native`
- `HPD-Media.Sip`, `.Stun`, `.Sctp`, `.Sdes`, `.Dtls.BouncyCastle`, `.LiveKit`

## Retired packages

These have no 0.9.8 version and will be deprecated on NuGet.org as Legacy:

| Retired | Use instead |
| --- | --- |
| `HPD-Agent.Audio`, `HPD-Agent.Audio.LiveKit`, `HPD-Agent.Audio.LiveKit.NativeAssets` | `HPD-Agent.Voice` |
| `HPD-Agent.MultiAgent`, `.AspNetCore`, `.HpdBase` | `HPD-Agent.Workflows`, `.AspNetCore`, `.HpdBase` |
| `HPD-Audio.Connections` | `HPD-Audio.Calls` |

The Agent sandbox packages retired in 0.9.7 (`HPD-Agent.Sandbox` and its provider packages) are still to be deprecated, with `HPD-Agent.Framework` and the HPD Environment providers as replacements.
