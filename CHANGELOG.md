# Changelog

All notable changes to the HPD AI Framework are documented in this file.

## Unreleased

### Workflows replace multi-agent orchestration

**Breaking.** These changes have no aliases or migration.

| Before | After |
| --- | --- |
| `HPD-MultiAgent`, `HPD.MultiAgent.*` | `HPD-Agent.Workflows`, `HPD.Agent.Workflows.*` |
| `[MultiAgent]`, `[MultiAgent<T>]` returning `AgentWorkflowInstance` | `[Workflow]`, `[Workflow<T>]` returning `GraphBuilder`, `GraphConfig`, or `WorkflowRef` |
| `StreamEvents` on the attribute | Removed. A workflow's events are always seen under the caller's thread |
| `ToolCallType`, `HPDCapabilityKind`, `CapabilityFunctionKind` value `MultiAgent` | `Workflow` |
| `AgentOperationSourceKind.MultiAgent` | Removed. Workflow operations use `Workflow`; `ProviderOperation` keeps its saved value |
| `IMultiAgentWorkflow`, `MultiAgentRuntime` | Removed |

**Saved data:** a thread in which an agent called a `[MultiAgent]` tool no longer loads.

A workflow tool call returns the output node's answer, not every node's text. A workflow is registered with `AddWorkflow` or returned by a `[Workflow]` method, and run with `RunWorkflowAsync`.

A workflow file is an HPD-Graph file, read with `AgentWorkflow.FromFile`. A node names a registered agent (`agentId`), writes its own (`agent`), or names a file beside the workflow file (`agentFile`).

`runtime.Workflows` creates, reads, updates, and deletes saved workflows, and `RunWorkflowAsync` runs them. They live in an HPD-Graph definition store, given with `WithWorkflowStore`; `HPD-Agent.Workflows.HpdBase` has a durable one. A run keeps the revision it started with. `IGraphDefinitionStore` gains `CreateAsync`, `SaveIfUnchangedAsync`, and `PersistenceCapability`.

A workflow run that the application stopped can be resumed: `runtime.WorkflowRuns` lists, resumes, and cancels runs. A run keeps its run configs. A workflow and its nodes take subagent run configs as well as run configs. Graph checkpoints carry the whole run state, and `IGraphDefinitionStore` now also keeps executions, checkpoints, and claims, so custom stores must implement them.

`QueueWorkflowAsync` runs a workflow later or in the background, with a due time and an idempotency key, and `runtime.WorkflowRuns.CancelAsync` cancels it. The queue is in memory unless `WithWorkflowQueue` gives another; `HPD-Agent.Workflows.HpdBase` has a durable one.

**Breaking.** The hosted multi-agent API is replaced. `MapHPDMultiAgentApi`, `IHPDMultiAgentWorkflowBackend`, its types, and `AddHPDMultiAgentHpdBase` are removed. `MapHPDWorkflowApi` maps the workflow routes of a hosted runtime, with `HpdWorkflowClient` for .NET and `WorkflowClient` for TypeScript.

The old multi-agent types are removed, with their configuration files, conversation policies, router agents, and `WorkflowHostBinding`. `WorkflowTracing` replaces `WorkflowTracingObserver`; `MetricsObserver` and `WorkflowMetrics` have no replacement.

### HPD-Graph

**Breaking.** Graphs are written in one format: `start`, `output`, node ids as keys, `handler`, `with`, `when`, `limit`, and `cases`. The old member names are refused, so saved graphs and queued activations in the old form no longer load.

Comparisons are case-sensitive unless a condition says otherwise, values of different kinds do not compare, and a default edge is followed only when no other conditional edge from its node is.

A map node writes its results as the `results` output, not as a bare list, and runs every item at once unless `maxParallel` limits it. A sub-graph or map item returns its output nodes' outputs, and starts without the outer graph's node results.

**Breaking.** A node asks a person only through `RequiresApproval`. `Suspended.ForHumanApproval`, `SuspendReason.HumanApproval`, `NodeApprovalTimeoutEvent`, `SuspensionOutcome`, and `SuspensionOptions` (with `WithSuspensionOptions`, `WithActiveWait`, `WithImmediateSuspend`, and the `suspensionOptions` document key) are removed. A node that suspends for an external task saves its checkpoint and stops the run; it no longer waits in process for an answer, and a checkpoint that cannot be saved fails the run. `ExecuteStreamingAsync` and `StreamingOptions` are removed; subscribe to the context's event coordinator.

**Breaking.** HPD-Graph sets no limits of its own: no iteration limit (it was 10, or 25 with iteration options), no limit on nodes running at once (it was four per processor), and no polling wait limit (it was an hour). `IterationOptions.MaxIterations` is removed. A limit that is set must allow something to happen. `[Workflow]` tools have no timeout unless `TimeoutSeconds` is set (it was 300). A loop whose condition never fails now runs until it is cancelled.

### The model transport is explicit

**Breaking.** These changes have no aliases or migration.

| Before | After |
| --- | --- |
| `AgentModelTransportMode.Auto = 0`, `Chat = 1`, `Realtime = 2` | `Chat = 0`, `Realtime = 1` |
| `AgentClientsConfig.Transport` was `AgentModelTransportMode`, default `Auto` | `AgentModelTransportMode?`, default `null` (not set) |
| `clients.transport` in JSON was a number | `"chat"` or `"realtime"`. `"auto"`, numbers, and other names are refused |
| A subagent used its parent's transport when it set none | A subagent never inherits its parent's transport |
| A `Realtime` run with no realtime client threw `InvalidOperationException` | It fails with the client setup diagnostic `transport.realtime_client_required` |

A run uses the first transport set: the run's `Clients.Transport`, the agent's, the runtime default, then `Chat`. A configured realtime client never selects `Realtime` by itself. An agent's own `Clients.Transport` now reaches its runs; before, only the run's did.

`AgentConfig.WithTransport` sets an agent's transport. `AgentRuntimeBuilder.WithDefaultTransport` sets it for every agent that sets none.

A `Chat` run with no chat client but a realtime client fails with `transport.chat_client_required`, whose guidance says how to set the transport to `Realtime`.

The generated TypeScript `transport` is `"chat" | "realtime"`.

### HPD-Agent.Audio removed; HPD-Agent.Voice is the audio package

**Breaking.** No aliases, no mapping of old fields, no legacy event decoder.

- Deleted packages: `HPD-Agent.Audio`, `HPD-Agent.Audio.LiveKit` (with its native assets and source generator), and the repository's browser and telephony leaves. `HPD-Agent.Voice` and `HPD-Agent.Voice.AspNetCore` are the audio packages; the provider packages (`HPD-Agent.Providers.Audio.OpenAI`, `.ElevenLabs`, `.Silero`, `.SmartTurn`) build on them.
- Removed from core: `AgentConfig.Audio` (`AudioConfig`, the `audio` JSON key), `AgentRunConfig.Audio` (`AudioRunConfig`), `WithAudio`, `WithAudioRuntimeAttachment`, `AudioInputMode`, `AudioOutputMode`, `AudioTransportConfig`, the audio policy, pacing and assistant-output types (`HPD.Agent.Audio`, `.Output`, `.Policies`), and the `MaximumAudio*` validation limits. A definition with an `audio` section is refused as an unknown field. `VoiceConfig` (`voice`) is the one audio configuration.
- Removed inputs: `AudioSessionInputEvent` (`AUDIO_SESSION_INPUT`), its handler, `AgentInputResult.AudioSession` (`"audioSession"`), and the `SessionControl` routing class; `AgentInputRoutingClass.ActiveControl` is now `1`.
- Removed events: the 17 `AssistantAudio*` output and playback events. Stored journals holding them are not decoded. The three `UserAudioTranscript*` events stay.
- Removed: the core runtime-participant coordinator (`RuntimeParticipant*V1`), and the `GraphExecutableFactoryCatalog` and `LiveAudioParticipantCatalog` generators (HPDA005 to HPDA007 are removed rules).
- `PushTextInputAggregationMode` moves to `HPD.Agent.Voice.Providers`; `PushTextToSpeechStreamRequest.PacingOptions` is removed (no provider read it).
- New: `VoiceConfig.Uploads` (`VoiceUploadsConfig`, also on `VoiceRunConfig`) decides what a run does with an audio file in a user message, in core. A chat model is assumed not to hear audio. `Handling` is `Transcribe` (the default: a transcript from the agent's speech-to-text client; with no speech-to-text client the run is refused with `uploaded_audio.no_speech_to_text`), `ReferenceOnly`, `Reject`, or `SendToModel` (the file unchanged, for chat models that take audio such as `gpt-4o-audio-preview`, Gemini or Voxtral; no speech-to-text needed). Refusals are `AgentRunConfigurationException`s with codes `uploaded_audio.*`. A realtime run always gets the file as audio. `AudioContent.TranscribedFromPropertyKey` marks a transcript, and `ReadAloud = WhenInputWasAudio` counts it as audio input.

### HPD.Agent.Authority removed

**Breaking.** No aliases or replacement types.

- Deleted the core `HPD.Agent.Authority` namespace (`src/HPD-Agent/Authority`): the authority journal (`IAuthorityJournalV1`, file and in-memory journals), the capacity, privacy capture-grant and copy-reservation ledgers, semantic input acceptance and handoff, session lifecycle admission, the provider catalog (`ProviderCatalogV1` and its contribution types) and their wire codecs. Only the deleted audio stack used them.
- `ProviderComposition.AuthorityCatalog`, `ProviderAuthorityCatalogFactoryV1` and the generated `GeneratedProviderComposition.AuthorityCatalog` accessor are removed; provider composition builds no authority catalog.
- Deleted the `AuthorityId`, `AuthoritySchemaLedger`, `CapacityDimension` and `CapacityGovernance` source generators and their manifests (`Authority/Generated/*.txt`). HPDA001 to HPDA004 are removed rules.
- Session journals, thread stores and channel stores are unaffected. Authority journal files written by earlier builds are no longer read.
- The `HPD-Agent.Authority.Tests` project is renamed `HPD-Agent.Permissions.Tests`; it holds the permission tests.

### HPD-Agent.Voice

`HPD-Agent.Voice` and `HPD-Agent.Voice.AspNetCore` answer phone and browser calls with a runtime's agents.

- `AgentConfig.Voice` (`VoiceConfig`, set with `WithVoice`) holds how an agent behaves on a call: greeting, approvals, read-aloud, barge-in, end of turn, output chunking and recording. `AgentRunConfig.Voice` (`VoiceRunConfig`) overrides it for one run, without the greeting. Both are in agent JSON as `voice`, refuse unknown fields, and write enums as names. Hosted `PATCH /agents/{agentId}` takes `voice`.
- `AddVoice` answers calls on the runtime: each caller has one channel, keyed `("call", caller)`, on the default agent unless `VoiceOptions.Binding`, `Route` or `Session` say otherwise, and the caller's speech interrupts a running turn. `AddWebRtcCalls` and `AddSipCalls` add routes on a call host the runtime owns, `AnswerCallAsync` answers a call from any host, and `DialAsync` places a call.
- In ASP.NET, `AddVoiceCalls` adds the application's call host, answered by the hosted runtime, and `MapVoiceCalls` maps its routes.
- A call is heard and answered. On a `Chat` agent: voice activity and end of turn (the agent's `Clients.VoiceActivity` / `Clients.EndOfTurn`, else Silero and Smart Turn), streaming speech-to-text committed at each end of speech, the turn sent to the caller's channel, and the reply spoken with the agent's text-to-speech client as it is synthesized. On a `Realtime` agent: one realtime session per call, playing the model's audio. Without a speech-to-text client the call is not heard and `UserAudioTranscriptFailedEvent` reports `stt.not_configured`.
- Barge-in pauses the agent's speech after `BargeIn.MinSpeech`. A real turn (at least `MinWords`, not a backchannel) cuts it, interrupts the running turn, and stores what the caller heard as the reply; with no turn, speech resumes after `FalseInterruptionTimeout`. `IPlaybackTracker` reports what was heard. Hanging up keeps what was heard.
- `GreetingMiddleware` says `Greeting` when a call starts, not again within `GreetingRedialWindow`. Permission requests are asked aloud and answered by speech or keypad (`Approvals`, `ApprovalTimeout`). `ReadAloudMiddleware` speaks the replies of runs that are not calls (`ReadAloud`) and stores the audio with `SpeechOutputArtifactCapturedEvent`. `AddVoice` registers both.
- A call's agent is fixed when the call opens: `VoiceOptions.Route` runs once, with no input. Use transfer or bridge to reach another agent or a person.
- `ICallControl.TransferAsync` does a SIP blind transfer (`CallTransferException` on refusal; success ends the call `Transferred`). `BridgeAsync` dials with `VoiceOptions.Dialer` and joins the calls, holding the agent while bridged (`CallBridgeException`). `Recording.CallAudio` stores a stereo WAV of the call; `Recording.ReplyAudio` stores each spoken reply as heard.
- `IVoiceCallMiddleware` adds `OnCallStartedAsync` and `OnCallEndedAsync` hooks to shared middleware. `CallStartedContext` has `CallId`, `AgentId`, `Voice`, `IsFirstCall`, `SinceLastCall` and `SayAsync`; `CallEndedContext` has `CallId`, `AgentId`, `Reason` and `Duration`.
- New settings: `VoiceBargeInConfig` (`MinSpeech`, `MinWords`, `ResumeAfterFalseInterruption`, `FalseInterruptionTimeout`), `VoiceTurnConfig` (`TranscriptWait`, `Commits`, `CommitTimeout`, `IgnoreBackchannels`, and silence thresholds), `VoiceOutputConfig`, `VoiceRecordingConfig`.
- New events: `CallStarted`, `CallEnded`, `CallTransferred`, `CallBridged`, `CallBridgeEnded` and `CallRecordingCaptured` (durable); `CallerSpeechStarted`, `CallerSpeechEnded` and the `SpeechOutput*` family, including `SpeechOutputPaused` and `SpeechOutputResumed` (live only, except the durable `SpeechOutputArtifactCaptured`).
- Feature contexts gain `SharedMiddleware`, `ReportErrorAsync`, `WaitForChannelOpenedAsync`, `ResolveTransport`, `AcquireClientsAsync` and `ContentStore`.
- `CallFailedEvent` (durable): a call that could not be set up or failed is hung up with `Error` (`ProviderErrorInfo`) and the client `Family` that did not resolve, on the conversation thread.
- **Breaking:** `SpeechOutputFailedEvent` carries `Error` (`ProviderErrorInfo`) in place of the string `ErrorMessage`: the text-to-speech provider's error as its error handler classified it (code, message, category, HTTP status, request id), or a framework code (`tts.not_configured`, `tts.no_audio`, `tts.format_unplayable`, `tts.synthesis_failed`, `speech.playback_failed`). `SpeechOutputFailedEvent` and `CallFailedEvent` implement `IErrorEvent`.
- Reply latency (D20). Preemptive replies: on a final transcript while the caller is quiet, the reply starts before the end of turn, held unspoken and unrecorded with no tool run; the sent turn adopts it when its text (case, punctuation and spacing ignored), history, instructions and tools match, else it is dropped without a trace. `VoiceTurnConfig.Preemptive` (`VoicePreemptiveConfig`: `Enabled` true, `MaxAttempts` 3, `MaxSpeechDuration` 10 s, `Timeout` 5 s). Core: `AgentChannel.PrepareReplyAsync`, `ChannelReplyPreparation`, `ChannelReplyPreparationOutcome`.
- **Breaking:** `SpeechOutputProgressEvent.HeardTextLength` is replaced by `Text`, the text spoken so far; a last progress event carries the whole message before `SpeechOutputCompletedEvent`. `VoiceOutputConfig.TranscriptTiming` (`Spoken` default, `Generated`) chooses when it is released.
- **Breaking:** `VoiceOutputConfig.FirstChunkMinCharacters` is removed: a sentence goes to speech at its end mark.
- Text-to-speech connections are warmed at call open (`ISpeechConnectionWarmup`, implemented by the OpenAI and ElevenLabs clients) and after 45 s idle; per-piece synthesis works one piece ahead, in order, cancelled on a cut. `CallTurnLatencyEvent` (live) reports each caller turn's timings.
- First-call fixes: a late first interim waits for its final instead of being sent alone; a turn of several utterances is one transcript under the user message's id; a turn ending in a hesitation waits twice `IncompleteSilence`, and one of only hesitation is not sent; a superseded turn's speech is cut (`IOutboundSpeech.CutTurnAsync`).
- OpenAI text-to-speech streams `/v1/audio/speech` as it arrives, for every model. OpenAI streaming speech-to-text connects with `intent=transcription` (`?model=` opened a conversation session that refuses transcription models).
- On net10.0, `HPD-Agent` references `System.Text.Json` 11.0.1 (also for consumers, `buildTransitive`): the net10.0 source generator dropped the init defaults of a partly given record section, such as `voice.turn`.

On a realtime agent, barge-in cuts playback and history but the provider keeps generating its full reply (Microsoft.Extensions.AI 10.11 has no response cancel or truncate).

#### Twilio and LiveKit routes

- `AddTwilioCalls(TwilioCarrierOptions, Action<CarrierCallsBuilder>?)` answers Twilio Media Streams calls on a carrier endpoint the runtime owns (`runtime.CarrierCalls`: `HandleWebhookAsync`, `AuthorizeMediaSocket`, `RunMediaSocketAsync`) and dials through Twilio's REST API. Playback is carrier-confirmed by Twilio's marks, so an interrupted reply keeps the text the caller heard. It can be added once.
- `AddLiveKitCalls(LiveKitOptions)` answers participants of LiveKit rooms (`runtime.LiveKitCalls`), and dials through LiveKit's SIP trunk when `LiveKitOptions.Sip` is set. Needs libopus.
- **Breaking:** with no `VoiceOptions.Dialer`, `DialAsync` and `BridgeAsync` use the first route added that dials (SIP, Twilio, LiveKit with SIP), not only SIP. Dialing through a carrier that assigns call ids (Twilio) used to throw; the call's binding is now registered once the carrier returns its id.
- `VoiceFeature` routes share one shape (`IVoiceCallRoute`, internal); `HPD-Agent.Voice` references `HPD-Audio.Carriers.Twilio` and `HPD-Audio.LiveKit`.

#### Calls on a thread

- `runtime.AnswerCallAsync(call, ThreadKey thread, string? agentId = null, ct)` runs a call on a thread the application owns: the call continues the thread's history, on its own channel `("call", callId)` attached to the thread and not persisted. The named agent answers the whole call; with none, `VoiceOptions.Route`, `Binding` or the default agent is chosen once. One live call per thread. A missing session or thread, no agent, or a busy thread throws `InvalidOperationException`; an unknown agent throws `KeyNotFoundException`.
- `runtime.AnswerWebRtcOfferAsync(offer, caller, thread, agentId?, endpoint?, ct)` checks the thread and agent, then answers a browser offer with a call on the thread, on `runtime.WebRtcCalls` or the `endpoint` of a route the application hosts. A call that joins a thread already holding messages is not greeted (`CallStartedContext.ContinuesConversation`). Refusals are `AudioCallException` (`NotFound`, `InvalidRequest`, `InvalidState`).
- `MapVoiceCalls` also maps `POST`, `PATCH` and `DELETE /sessions/{sessionId}/threads/{threadId}/voice` when a WebRTC route is added: the offer and an optional `agentId` query parameter in, `{sdp, type, pc_id}` out, the caller from the WebRTC route's `IdentifyCaller`, refusals as `application/problem+json` (`not_found` 404, `invalid_state` 409, `invalid_request` 400). The conventions `MapVoiceCalls` returns cover these routes.
- HPD RealtimeMedia: `WebRtcAudioCallEndpoint.HandleOfferAsync(request, caller, AudioCallHandler handler, ct)` and `AudioCallHost.AdmitAsync(id, route, create, handler, ct)` run one call with its own handler; `WebRtcRoute` (`GetServices<WebRtcRoute>()`) exposes an `AddWebRtc` route's endpoint, options and `IdentifyCaller(HttpContext)`.
- TypeScript: `@hpd-research/hpd-agent-client/voice` exports `connectVoice` and `VoiceCall` (`transcript`, `text`, `request`, `state`, `event`; `respond`, `interrupt`, `hangUp`, `thread`), observing the thread with `threadAndDescendants`. `@hpd/realtime-media-client` is an optional peer dependency used only by that entry point. `HpdTransport` gains `resolveUrl`, `clientHeaders` and `clientFetch`.

### Bots answer requests and stop turns

**Breaking.** No aliases.

- Discord, Telegram and WhatsApp render every answerable request with answer controls instead of text saying it can't be answered there: Discord buttons and an Answer… modal (five questions at most); Telegram inline buttons; WhatsApp reply buttons, or a list message beyond three (ten rows at most). Telegram and WhatsApp answer other questions with the conversation's next message, which is not sent to the agent. Buttons carry a stateless token of the request id and the choice's index (`hpd:c:`, `hpd:o:`, `hpd:a:`), within Telegram's 64-byte `callback_data`.
- Teams renders every request as an Adaptive Card: choices as buttons (`hpd.permission.select`), questions as inputs with Submit (`hpd.request.answer`, inputs `q0`, `q1`, …). A late click is told the request is no longer waiting.
- Stop controls: a Stop button on Discord's placeholder and `/stop`; `/stop` on Telegram and Teams; the message `stop` on WhatsApp. Each calls `BotChannels.InterruptAsync` and is not sent to the agent.
- Discord downloads attachments into the input (`DiscordBotConfig.MaxAttachmentBytes`, 20 MB) instead of linking them in the text.
- Teams posts proactively when no Teams turn is open: it keeps each conversation's reference and adapter when the conversation opens or is continued, and posts turns from your own code, late requests and cards, and turns read back after a restart. The `[ContinueConversation]` handler opens the conversation's channel instead of replying with a fixed string. A message with only file uploads is sent to the agent.

### Agent client access

**Breaking.** These changes have no aliases or migration.

| Before | After |
| --- | --- |
| `AgentClientSet.Chat`, `TextToSpeech`, `SpeechToText`, `Realtime`, `ImageGenerator`, `EmbeddingGenerator`, `HostedFiles` | `GetChatAsync` (new), `GetTextToSpeechAsync`, `GetSpeechToTextAsync`, `GetRealtimeAsync`, `GetImageGeneratorAsync`, `GetEmbeddingGeneratorAsync`, `GetHostedFilesAsync` |
| `AgentClientSet.GetProviderComponentAsync` | `GetVoiceActivityAsync<T>` and `GetEndOfTurnAsync<T>`, resolved from the agent's configuration |
| `AgentClientSet.Empty`, `ForChat`, public constructor | Removed or internal |
| `ProviderFamilyClientRuntime` (public) | Internal |

`AgentRuntime.AcquireClientsAsync(agentId, run?)` (also on the feature context) returns an agent's clients for work outside a run, resolved as its runs resolve them: run selection, client objects, provider configuration, family middleware, client cache and credentials. Dispose the set to release them. The old properties were filled only for client objects, so a named provider such as `WithElevenLabsTextToSpeech` was null through them; this also fixes `HPD-Agent.Audio` text-to-speech output with a named provider. A subagent now gets its caller's non-chat client objects when it inherits them; before, only the chat client was lent.

### Streaming speech-to-text commits

**Breaking.** These changes have no aliases or migration.

- The streaming speech-to-text contracts are public in `HPD-Agent.Voice` (`HPD.Agent.Voice.Providers`). The push text-to-speech contracts, `TextToSpeechCapabilityProfile`, `AudioSessionId`, `OutputFlowId` and `ResponseId` move there from `HPD.Agent.Audio` and `HPD.Agent.Audio.Output`.
- A final transcript names the commit it answers (`StreamingSpeechToTextObservation.CommitOperationId`). A commit with no audio is `StreamingSpeechToTextCommitDispatchOutcome.Empty` and is not an error. Padding a provider adds is `StreamingSpeechToTextCommitDispatch.PaddingSamples`.
- `StreamingSpeechToTextCommitStrategy` means the same for every provider; `Manual` is the default.
- On calls, `VoiceTurnConfig.Commits` (`Local` default, or `Provider`) chooses who commits, and `VoiceTurnConfig.CommitTimeout` (5 s) lets go of a commit whose final never arrives. A final for a turn already sent is dropped.
- OpenAI: provider turn detection on `gpt-transcribe`, tuned with `OpenAISttOptions.ServerVadThreshold`, `ServerVadPrefixPaddingMilliseconds` and `ServerVadSilenceDurationMilliseconds`; several commits in flight; an empty commit no longer fails the session.
- ElevenLabs: `VadThreshold`, `VadSilenceThresholdSeconds`, `MinSpeechDurationMilliseconds` and `MinSilenceDurationMilliseconds` are validated; commits shorter than 0.3 s are padded and empty ones skipped.

### Silero and Smart Turn providers

**Breaking.** These changes have no aliases or migration.

- `HPD-Agent.Providers.Audio.Silero` creates `IVoiceActivityDetector` components over `HPD-Audio.VoiceActivity.Silero` and no longer references `HPD-Agent.Audio`. `WithSileroVoiceActivity(string? modelPath = null, ...)`: the model path is optional; null uses the shipped model.
- `SileroModelArtifact` moves to `HPD.Audio.VoiceActivity.Silero`; `OfficialSha256` and `OfficialLength` are `Sha256` and `Length`; `OnnxRuntimeVersion` and `NativeRuntimeAssets` are removed. `SileroAudioProvider` implements `IProviderClientFactory<IVoiceActivityDetector>` instead of `IVoiceActivitySourceProvider`.
- New `HPD-Agent.Providers.Audio.SmartTurn` (`smart-turn`) with `WithSmartTurnEndOfTurn` and `SmartTurnEndOfTurnOptions`.
- `SileroVoiceActivityModel.Shared` and `SmartTurnDetector.Shared` load each model once per process per settings.

### Realtime call audio

- `RealtimeCallSession` holds one realtime provider session for a whole call: a call adds it to its channel as a capability, streams audio with `AppendAudioAsync`, ends turns with `CommitTurnAsync`, and disposes it at hang-up.
- Fixed: a realtime call continuing a conversation answered the earlier call's question. History went as the first response's `response.input`, which OpenAI uses as that response's whole context, and only user messages were sent. Now a session is given every message it has not seen (user, assistant and system text, tool calls and results), in order, as conversation items before the turn; replies and submitted tool results are not sent back, and no response request carries input. A non-call run about another conversation opens a new session. The OpenAI provider sends assistant items as `output_text`.
- Fixed: a call that continues a conversation (a caller's later call after they spoke on an earlier one) is no longer greeted, on chat and realtime models alike. `CallStartedContext.ContinuesConversation` covers a caller's own channel.
- Fixed: a realtime run that sends text messages as items (such as a second call on a thread, which sends the first call's turns) failed with `string_above_max_length`, because the item ID was the 36-character message ID. A message ID over 32 characters, or with characters other than letters, digits, `_` and `-`, is now sent as `item_` plus 27 hex digits of its SHA-256, the same for the same message.
- `AssistantAudioDeltaEvent` (`ASSISTANT_AUDIO_DELTA`) streams a realtime model's speech for an assistant message. Live only; the generated TypeScript client includes it.
- Realtime runs decode uploaded MP3 and WAV to PCM and refuse other compressed formats. A user message with no text is stored in its place so its transcript can fill it.
- Spoken approvals on realtime calls. While a permission request waits, the caller's speech is committed with `RealtimeCallSession.CommitAnswerAsync`: no response is asked for, so the model does not reply. Its transcript goes to the returned `RealtimeCallAnswer` (`ReadTranscriptAsync`, `RealtimeCallAnswerTranscript`), and the voice call matches it as on a chat call. Before the answer is given, `RealtimeCallAnswer.DeleteAsync` removes its item from the model's conversation; when the request closed elsewhere first, `ContinueAsTurn` keeps it as an ordinary turn. The caller's transcript events of an answer are published with no stored message. Keys still work on phone lines. Before, a realtime call answered by keypad only, and a browser call could not answer at all.
- A realtime call publishes the caller's transcript of each turn as it arrives (`RealtimeCallSession.PublishesCallerTranscripts`, `ReadCallerTranscriptsAsync`, `RealtimeCallerTranscript`), also while the turn waits on a permission request; the turn still makes it the message's text. A transcript that arrives before the commit names its item waits for the item, so it reaches only its own answer or turn.
- A realtime turn ended by a denied permission asks the model for no response, as a chat turn ends with no reply (`IAgentInteractiveModelTurnExecutor.SubmitToolResultsAsync(results, request, requestResponse, ct)`, a default interface method). Before, the response was asked for and never read, and the caller's next turn got the denial's reply instead of its own.
- `RealtimeCallSession` is now the one reader of its provider session for the whole call. Events of an answer go to the answer, the provider's acknowledgement of a delete and errors about a delete are dropped, and every other event is queued for the call's turns, so events between turns are kept. Realtime runs outside a call still read the provider session directly.
- New messages: `DeleteConversationItemRealtimeClientMessage` (`ItemId`) and `ConversationItemDeletedRealtimeServerMessage` (`ItemId`, type `ConversationItemDeleted`). The OpenAI realtime client sends the first as `conversation.item.delete` and maps `conversation.item.deleted` to the second. It also sets `ErrorRealtimeServerMessage.OriginatingMessageId` from the error's `event_id`, which Microsoft.Extensions.AI 10.11 leaves empty, so a rejected commit or delete is not read as a failed response. A provider that does not support deletion ignores the message, and the answer stays in the model's conversation.

### HPD-RealtimeMedia: outbound audio pause

- `AudioCall.PauseOutboundAudioAsync` pauses running playbacks, keeping their unplayed audio, and returns `AudioPlaybackPause(PausedAt, Held, Paused)`. `AudioCall.ResumeOutboundAudio` sends the kept audio and goes on. `AudioCallPlayback.IsPaused`; `AudioPlaybackEventKind.Paused` and `Resumed`. A clear or hang-up while paused ends the playback at the pause point.
- Call kinds pause for themselves with the protected `PauseOutboundAudioForCallKindAsync` / `ResumeOutboundAudioForCallKind`; playback goes on once neither the application nor the call kind holds it.
- **Behaviour change.** A SIP hold (`SipAudioCall.HoldAsync`) now pauses running playbacks until `ResumeAsync`; before, their audio was dropped and reported as played. A LiveKit call whose room media is down now pauses its playbacks until the rejoin instead of dropping their audio.

## HPD-Agent 0.9.7 - 2026-11-21

### Highlights

- Debugging is built into the coding harness, which now uses Environment sandbox bindings.
- Preserve image tool results, restore thread history, and preserve external function input contracts.
- Expose agent resources and add optional host-defined configuration validation limits.
- Preserve deferred provider selection while reporting missing clients, models, local model paths, credentials, and provider configuration through structured setup diagnostics.
- Expand Agent Studio creation, inspection, lifecycle, and observability capabilities; Studio follows a separate release path.

### Agent client setup diagnostics

Provider validation now returns stable `ProviderValidationIssue` values instead of English-only error strings. Provider resolution and authentication failures expose `ClientSetupDiagnostic` through typed exceptions and `MessageTurnErrorEvent.ClientSetup`. Direct `RunAsync(...)` callers still receive the exception and must catch `IClientSetupFailure` when the host should continue.

The generated TypeScript event contract includes `clientSetup` on `MESSAGE_TURN_ERROR`.

### Agent sandbox package consolidation

`HPD-Agent.Framework` now includes `WithSandbox(...)`. Remove the retired
Agent sandbox package references, install the Environment provider for your
backend, and pass that provider to `WithSandbox(...)`.

| Retired NuGet package | Replacement packages |
| --- | --- |
| `HPD-Agent.Sandbox`, `HPD-Agent.Sandbox.Core` | `HPD-Agent.Framework` and the selected Environment provider |
| `HPD-Agent.Sandbox.HostProcess`, `HPD-Agent.Sandbox.Local` | `HPD-Agent.Framework` and `HPD-Environment.HostProcess` |
| `HPD-Agent.Sandbox.HostContainers` | `HPD-Agent.Framework` and `HPD-Environment.HostContainers` |
| `HPD-Agent.Sandbox.VirtualMachine` | `HPD-Agent.Framework` and `HPD-Environment.Virtualization.Apple` |

Provider configuration and default workspace authorization live in host setup.
A run document can select an approved workspace by ID:

```yaml
workspace:
  id: repo-a
```

For release, publish the replacement packages first. Then deprecate the retired
package versions on NuGet.org as **Legacy**, with `HPD-Agent.Framework` as the
recommended alternate and the relevant provider named in the migration message.

## HPD-Agent 0.9.6 - 2026-11-15

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.6`.
  Public APIs, serialized events, persistence formats, hosted integration
  surfaces, and generated SDK contracts remain pre-1.0.

### Added

- The session-first TypeScript client now covers stored agents, sessions,
  threads, content, executions, subagents, evaluations, observations, history
  projection, client tools, and generated client families.
- Portable OpenAPI authoring schemas now expose reference-aware generated model
  types for tool definitions, harnesses, middleware, clients, and provider
  authentication.
- The TypeScript SDK exposes a generated-model-backed `model(...)` helper and
  typed client-tool harness definitions.
- Headless thread controllers now support extensible projections, tool work
  parts, timeline and revision APIs, branch navigation, and fork controls.
- Portable agent definitions support partial updates, explicit section and
  metadata clearing, and rejection of unknown configuration fields.
- Tool-harness builder configuration and named executable policies now
  materialize into durable agent policy and runtime configuration.

### Changed

- HPD-Agent runtime packages now target .NET 10 LTS and .NET 11 STS. .NET 8
  and .NET 9 reached end of support on 2026-11-10 and are no longer part of
  the package support matrix.
- Agent configuration validation now distinguishes structural validity from
  operating-policy ceilings. User-authored agent definitions own turns, retries,
  and resilience thresholds; hosts can opt into explicit limits through
  `HPDAgentHostOptions.ValidationLimits`.
- The event precompiler now targets .NET 10 and uses major-version runtime
  roll-forward, so it runs on .NET 10 or a newer installed runtime.
- Source generators and the event precompiler now use Roslyn 5.12.
- ASP.NET Core OpenAPI packages select the matching .NET 10 or .NET 11
  dependency and OpenAPI model surface per target framework.
- `AgentRunConfig` is the single invocation surface for stored and direct agent
  runs. Serialized agent definitions own durable configuration while execution
  configuration applies to one run.
- Public Agent and client-tool authoring types now derive from the generated SDK
  contract and no longer maintain parallel portable model definitions.

### Fixed

- Provider history and distributed-chat caching now stay aligned when cached
  responses are reused across turns.
- Windows host-process isolation and multi-target framework build compatibility
  received pre-release hardening.
- The event precompiler is now visible in the solution restore graph, avoiding a
  clean-build failure when its generated project assets have not been created.

## HPD-Agent 0.9.5 - 2026-11-09

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.5`.
  APIs, serialized events, persistence contracts, and hosted integration
  surfaces remain pre-1.0 while compatibility testing continues.
- Hosted DTOs, route names, service contracts, persistence projections, and TUI
  runtime interfaces are tracked 1.0 compatibility candidates.
- Error formatting continues to include detailed exception messages by default.
  Applications that expose model-facing errors should set
  `IncludeDetailedErrorsInChat` to `false` when tool exception text is sensitive.

### Added

- Added an OpenAPI 3.1-driven SDK generation pipeline with a versioned,
  deterministic SDK IR, conformance fixtures, and C#, TypeScript, Python, and Go
  generators. Generated C# clients use the new `HPD-Agent.Client` runtime for
  bounded retries, resumable SSE cursors, replay-safe request policy, typed
  client tools, and AOT-safe serialization.
- Added runtime-owned event and input extension schemas. Applications can
  validate, persist, discover, authorize, publish, and dispatch tenant-defined
  live or durable events and trusted inputs without recompiling core event
  classes. Generated SDK clients can materialize typed runtime-extension
  payloads from the runtime catalog.
- Added backend-neutral `HPD-Agent.Sandbox` composition with capability
  admission, shared process/workspace bindings, and adapters for HPD Environment
  Host Process, Host Containers, and Apple Virtual Machine backends.
- Added `HPD-Environment.Search.Ripgrep` with verified ripgrep bundles for
  macOS arm64/x64 and Linux x64/arm64. Workspace search now provisions and
  invokes the bundled executable through the selected Environment process
  boundary, with managed search retained as the compatibility fallback.
- Added explicit native tool-output offloading through `[Offload]`, run-level
  `ToolOutputConfig`, immutable content bundles, sensitivity classification,
  and bounded `Content` list/stat/read retrieval scoped to a session and owned
  by a thread. Restricted content metadata remains inspectable while restricted
  bodies are not model-retrievable.

### Changed

- Agent applications construct runtimes through `AgentBuilder`; the prepared
  `Agent` constructor is internal so ownership and provider lifecycle remain
  builder-managed.
- Runtime-defined durable extension events are explicitly recorded in the
  first-party durable-event compatibility inventory.
- Event durability now distinguishes canonical recovery and replay facts from
  live diagnostics; execution snapshots, retries, content-storage mechanics,
  and skill/read/script activity remain observable without entering thread
  journals.
- `AgentBuilder` can override overridable event durability before the session
  store is created. Recovery-critical events marked required-durable reject
  live-only overrides.
- Event contracts carry generated JSON-shape digests. Public subagent
  discriminators use the canonical `SUBAGENT_*` prefix.
- Streaming text and reasoning deltas are coalesced above the session-store
  abstraction, including for custom stores that do not implement
  `IThreadDeltaStore`.
- Event and input envelopes require wire version `1.0`; missing, null, or
  unsupported versions fail closed.
- Application capability composition is source-generated and shared across
  ASP.NET and Native AOT hosts.
- ToolHarness construction, retry lifecycle, permission authorization, sandbox
  escalation, and native tool-output retrieval use the planned 1.0 contracts.
- Middleware `OnErrorAsync` now observes terminal model, function, iteration,
  message-turn, input, runtime, and thread-fork failures exactly once.
- Configured middleware is required: missing registry entries, unresolved
  dependencies, and constructor failures now stop agent construction.
- Function middleware scopes apply consistently to `BeforeFunctionAsync`,
  `WrapFunctionCallAsync`, and `AfterFunctionAsync`; skill scopes use typed
  capability relationships.
- Provider composition now merges compatible backend contributions from
  packages that add different client families to the same provider.
- Communication tools are now opt-in capabilities: `Parent` is enabled only for
  controlled subagents or explicit builder configuration, and `AskUser` is
  disabled by default. Function retry behavior resolves replay safety from the
  exact HPD function or action contract.
- Realtime user-transcript failures expose structured provider code, category,
  retryability, status, request ID, and retry-delay details.
- `HPD-Agent.Audio.LiveKit` is packaged with its managed transport and verified
  native assets.
- The 0.9.5 packages retain the required prerelease Azure OpenAI SDK and NLP
  evaluation package; the prerelease scope is limited to those upstream
  dependencies and is documented in the release notes.
- The `HPD-Agent.Audio` public surface is now explicitly baselined. Runtime
  clocks, ID factories, deterministic runners, fake providers, in-memory
  projection helpers, and low-level output implementation services are internal.
- Version suffixes were removed from audio and audio-provider type names and
  implementation file names. Protocol-version information remains in schema
  identifiers, payload tags, and genuine legacy compatibility contracts.
- The evaluation consumer surface is limited to builder extensions, evaluators,
  datasets, reports, persistence contracts, events, and documented value types.
  Live evaluation middleware, judge-trace middleware, generated state
  registries, and source-generator diagnostics are internal.
- Deterministic and NLP evaluator implementations are factory-backed behind
  `Eval`, while built-in red-team plugins and strategies are created through
  stable factories. Their concrete implementations remain internal.
- A core evaluator registry now supplies stable IDs, default policies, judge
  requirements, metric names, and required contexts to the hosted catalog.
- Evaluation metrics now honor explicit `EvaluationMetricInterpretation.Failed`
  values before applying HPD's numeric pass-rate fallback.
- Structured batch inputs require an explicit `RunEvalsOptions<T>.InputFormatter`;
  HPD no longer silently sends `ToString()` output to the agent.
- Live evaluation defaults deterministic evaluators to `MustAlwaysPass` and
  model-judged or custom evaluators to `TrackTrend`. Global judge fallback is
  configured through `UseEvaluationJudgeConfig`.
- Evaluation packages now have a dedicated public API baseline and runnable
  package documentation.
- Optional HPD Base adapters now provide restart-durable agent definitions,
  session metadata, atomic thread journals, streaming-delta recovery,
  evaluation scores/runs, immutable dataset versions, case history, and diffs.
  The adapters target `net10.0` to match HPD Base.
- Durable dataset storage requires source-generated input metadata through
  `DatasetCodec<TInput>`, avoiding reflection-based generic persistence.
- Live evaluation publishes `EVAL_PERSISTENCE_FAILED` when score persistence
  fails instead of silently losing the result.
- Evaluation HTTP endpoints distinguish validation errors (`400`), missing
  stores (`503`), cancellation, and unexpected storage failures (`500`).
- Generated event-module providers now use stable module-derived names rather
  than hash-suffixed public type names.
- The skills consumer surface is limited to authoring and extension contracts.
  Capability projection, generated function references, content-store sources,
  and script argument construction are internal. Validated skill and script
  instances can only be produced through their factories.

### Breaking

- Removed the durable `ITERATION_CONTEXT_SNAPSHOT` event and its snapshot
  models. It duplicated model-bound context and schemas without participating
  in execution recovery or thread projection. Journals containing this
  discriminator are intentionally not replay-compatible with the planned 1.0
  contract.
- Removed unsupported model-iteration and session skill activation lifetimes,
  along with the redundant `SkillRuntimeOptions.ActivationLifetime` setting.
  Skills activate for the remainder of the current message turn.
- Sandbox package identities were reorganized around the Environment provider
  boundary. `HPD-Agent.Sandbox.Core` and `HPD-Agent.Sandbox.Local` were removed;
  use `HPD-Agent.Sandbox` plus the relevant `HPD-Agent.Sandbox.HostProcess`,
  `HPD-Agent.Sandbox.HostContainers`, or `HPD-Agent.Sandbox.VirtualMachine`
  adapter. The former
  `HPD-Agent.Sandbox.AppleVirtualization` package is now
  `HPD-Agent.Sandbox.VirtualMachine`.
- Environment package identities were reorganized.
  `HPD-Environment.Abstractions` became `HPD-Environment.Contracts`;
  `HPD-Environment.AppleVirtualization` became
  `HPD-Environment.Virtualization.Apple`; and `HPD-Environment.Local` was
  replaced by the separate `HPD-Environment.HostProcess` and
  `HPD-Environment.HostContainers` providers.
- HPD Base NuGet IDs changed from `HPD.Base.*` to `HPD-Base.*`. Assembly names
  and `HPD.Base` namespaces remain unchanged.

### Fixed

- Generated ASP.NET bot webhook routes now execute adapter responses, preserving
  status codes, headers, and bodies for platform verification and error signaling.
- `MapHPDBots()` now lets each adapter apply its own default mapping, including
  the Microsoft 365 Agents SDK endpoint used by Teams.
- MCP and OpenAPI implementation types no longer leak into the 1.0-targeted consumer
  surface. Generated-code bridges are hidden from IntelliSense, and package docs
  now provide complete setup, permission, authentication, and response-shaping
  examples. A central MCP/OpenAPI guide documents package selection, public API
  boundaries, Native AOT, and troubleshooting.
- OpenAPI source loading now emits structured warnings for skipped operations and
  fails with `OpenApiSourceProducedNoOperations` instead of silently producing an
  empty tool catalog. `AllowEmptyCatalog` provides an explicit opt-in.
- Retry middleware now resolves the selected provider error handler at build time
  and routes OpenAPI functions through `OpenApiErrorHandler` for status and
  `Retry-After` classification.
- Bot streaming failures are reported through `ILogger` without logging user
  message content to the console.
- Bot NuGet packages now include package-specific setup documentation.
- Skill declarations reject provider-unsafe model names at runtime and with
  `HPDSKILL019` during source generation.
- Malformed directory-skill metadata now identifies the exact skill file,
  script path, and missing or invalid field.
- Windows coding file mutations now reject reserved device names and trailing
  whitespace/dot variants before path resolution can redirect the operation to
  a device. Command-output and language-server readers now share files with
  concurrent Windows readers instead of failing on mandatory sharing locks.
- Evaluation report percentages now use invariant numeric formatting.
- Shipping projects now build warning-clean under warnings-as-errors.
  Reflection-based serialization and enum paths were replaced with generated
  metadata, nullable and AOT contracts were corrected, and analyzer release
  tracking was added.

### Deprecated

- `HPD-Agent.ToolHarness.FileSystem` is deprecated. It remains available for
  migration but is not a supported workspace-isolation or command-execution
  security boundary. New applications should use
  `HPD-Agent.ToolHarness.Coding` for trusted coding workspaces or an HPD sandbox
  runtime for untrusted workloads.

### Release and validation

- NuGet publication now requires the reusable cross-platform build-and-test gate.
- The release train validates checked-in DX, audio, evaluation, MultiAgent, MCP,
  and OpenAPI public API baselines before publication.
- The Agent package train includes the client, provider-neutral MultiAgent
  ASP.NET Core routes, and ASP.NET Core OpenAPI and evaluation integrations.
- The release train now publishes HPD Base and `HPD-Graph.Base` between the
  shared foundations and Agent packages, waits for each version to become
  available on NuGet, and then publishes all three `net10.0` HPD Base Agent
  adapters against those exact dependency versions.
- The composed release publishes Auth Core and ControlPlane before Base, then
  publishes the remaining Auth packages after Base. This preserves the real
  dependency direction without requiring an externally supplied Auth version.
- `HPD-Agent.MultiAgent.AspNetCore` remains provider-neutral. Its optional
  `HPD-Agent.MultiAgent.HpdBase` adapter is included after the coordinated
  HPD Base and HPD Graph releases. `HPD-Agent.Studio` retains its separate
  release path.

## 0.9.2 - 2026-11-02

### Added

- Declarative MCP server and OAuth configuration through `AgentConfig`.
- Source-generated permission descriptors and MCP capability-to-permission resolution.
- Inheritable tool-harness capabilities with centralized activation and sub-agent configuration overrides.
- Function-level capability collapsing through generated metadata and selectors.
- Unified declarative workflow runtime with typed output contracts, graph-host bindings, recovery validation, and node result metadata.
- Structured-output resolution and canonical tool-argument handling across nested agent projections.
- Scoped command, debugging, exploration, and tool-call activity state, including turn-scoped sandbox capability approval.
- A single-input `Release HPD Agent and Dependencies` workflow that publishes the complete Agent dependency train in dependency order.

### Changed

- HPD-Environment now owns process-isolation planning contracts, sandbox plans, domain-pattern parsing, and the sandbox isolation compiler/planner implementation.
- HPD-Agent now consumes those contracts from HPD-Environment; Environment no longer depends on Agent packages or Agent build targets.
- Environment Apple Virtualization packages now have a clean dependency direction: Environment must be published before Agent.
- Agent configuration serialization now shares the framework YAML/JSON configuration bridge.

### Fixed

- Workflow execution now drains pending event inboxes before reporting completion.
- Execute-command completion and output handling now preserve terminal results during streaming and completion transitions.
- YAML and JSON configuration serialization now use a consistent document and bridge representation.

### Breaking

- Sandbox planning contracts including `SandboxExecutionContext`, `SandboxEnforcementLocation`, `SandboxPlanEnvelope`, `ISandboxPlanner`, and `SandboxIsolationPlan` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Contracts`.
- `DomainPattern` and `DomainPatternKind` moved from `HPD.Agent.Sandbox.Policy` to `HPD.Environment.Contracts`.
- `SandboxIsolationPlanner` and `SandboxIsolationCompiler` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Runtime`.
- Consumers of those types must update namespace imports and publish HPD-Environment before HPD-Agent.
- The serialized sandbox-plan schema identifier remains `hpd.agent.sandbox.plan` for wire compatibility.
