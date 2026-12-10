// Hand-written entry point `@hpd-research/hpd-agent-client/voice`: a browser call on an agent thread.
// It is the only part of the package that imports the realtime client (`@hpd/realtime-media-client`, an optional peer
// dependency), and nothing in the main entry point imports it, so a text-only bundle holds no WebRTC code.
import {
  RealtimeAudioCall,
  type RealtimeAudioCallOptions,
  type RealtimeAudioCallState,
} from '@hpd/realtime-media-client';
import { Thread, type AgentClient, type RespondResult } from './client.js';
import type { HpdAgentEvent, HpdAgentResponseInput } from './generated/events.js';
import type {
  HPDAgentClientToolsClientToolInvokeRequestEvent,
  HPDAgentParentQuestionRequestEvent,
  HPDAgentPermissionRequestEvent,
  HPDAgentUserQuestionRequestEvent,
} from './generated/models.js';
import type { EventDelivery, EventRoute, ThreadKey, ThreadObservation } from './observation.js';
import type { RequestOptions } from './runtime.js';

/** Where a call is in its turn: set up, hearing the caller, the agent working, the agent speaking, or over. */
export type VoiceState = 'connecting' | 'listening' | 'thinking' | 'speaking' | 'ended';

/** What the caller said: the turn's text so far, and whether the turn is complete. */
export interface VoiceTranscript {
  readonly messageId: string;
  readonly text: string;
  readonly final: boolean;
  readonly route: EventRoute;
}

/**
 * What the agent is saying: one assistant message's text so far, from the start of the message. A message that is
 * spoken is reported from its speech as the caller hears it (`spoken: true`), after any events with its generated text;
 * a cut message ends with the text the caller heard. Show the latest event per `messageId`.
 */
export interface VoiceText {
  readonly messageId: string;
  readonly text: string;
  readonly final: boolean;
  readonly spoken: boolean;
  readonly route: EventRoute;
}

/** A request the agent (or a subagent) waits on: answer it with {@link VoiceCall.respond}, or by voice on the call. */
export interface VoiceRequest {
  readonly requestId: string;
  readonly event:
    | HPDAgentPermissionRequestEvent
    | HPDAgentUserQuestionRequestEvent
    | HPDAgentParentQuestionRequestEvent
    | HPDAgentClientToolsClientToolInvokeRequestEvent;
  /** `route.origin` is the thread the request was raised on, which its answer goes to. */
  readonly route: EventRoute;
}

/** Any event under the call's thread, including voice events this client has no type for (`CALL_STARTED`, ...). */
export type VoiceEvent = EventDelivery<HpdAgentEvent | Record<string, unknown>>;

export interface VoiceEvents {
  transcript: VoiceTranscript;
  text: VoiceText;
  request: VoiceRequest;
  state: VoiceState;
  event: VoiceEvent;
  /** The call or the thread's observation failed; the call ends. */
  error: unknown;
}

export type VoiceHandlers = { [Event in keyof VoiceEvents]?: (value: VoiceEvents[Event]) => void };

/** Options for {@link connectVoice}: the thread, the agent, and the realtime call's options except its endpoint. */
export interface ConnectVoiceOptions extends Omit<RealtimeAudioCallOptions, 'endpoint'> {
  readonly sessionId: string;
  readonly threadId: string;
  /** The agent that answers the whole call; omitted, the host chooses (by default its default agent). */
  readonly agentId?: string;
  /** Handlers attached before the call starts, so no early event is missed. */
  readonly on?: VoiceHandlers;
}

/**
 * Calls an agent on an existing thread from the browser: the call continues the thread's history, and every turn,
 * spoken or typed, lands on the thread. The offer goes to the thread's `POST .../voice` route; the call's transcript,
 * the agent's text, its requests and the call's state come from observing the thread with `threadAndDescendants`, so
 * subagent threads and another agent answering are seen on the same stream.
 *
 * ```ts
 * const voice = await connectVoice(client, { sessionId, threadId, agentId: 'support' });
 * voice.on('transcript', t => ui.caption(t.text, t.final));
 * voice.on('request', r => ui.showApproval(r));
 * await voice.hangUp();
 * ```
 */
export async function connectVoice(client: AgentClient, options: ConnectVoiceOptions): Promise<VoiceCall> {
  const { sessionId, threadId, agentId, on, ...callOptions } = options;
  if (!sessionId || !threadId) throw new TypeError('connectVoice needs a sessionId and a threadId.');
  const thread = new Thread(client.api, sessionId, threadId, agentId);
  const voice = new VoiceCall(client, thread);
  const attach = <Event extends keyof VoiceEvents>(name: Event): void => {
    const handler = on?.[name];
    if (handler) voice.on(name, handler);
  };
  for (const name of Object.keys(on ?? {})) {
    attach(name as keyof VoiceEvents);
  }
  await voice.start(callOptions, agentId);
  return voice;
}

/** A browser call on an agent thread, from {@link connectVoice}. */
export class VoiceCall {
  private readonly listeners = new Map<keyof VoiceEvents, Set<(value: never) => void>>();
  private readonly pending = new Map<string, VoiceRequest>();
  private readonly speaking = new Set<string>();
  private readonly executions = new Set<string>();
  private readonly generated = new Map<string, string>();
  private readonly spoken = new Map<string, string>();
  private realtime: RealtimeAudioCall | null = null;
  private observation: ThreadObservation | null = null;
  private connected = false;
  private ended = false;
  private current: VoiceState = 'connecting';

  /** @internal Use {@link connectVoice}. */
  constructor(
    private readonly client: AgentClient,
    /** The call's thread: its history, sends, forks. */
    readonly thread: Thread,
  ) {}

  /** The realtime call: microphone, playback, statistics, DTMF. */
  get call(): RealtimeAudioCall {
    if (!this.realtime) throw new Error('The call is not connected yet.');
    return this.realtime;
  }

  /** The call's id on the server, once the offer is answered. */
  get callId(): string | null {
    return this.realtime?.pcId ?? null;
  }

  get state(): VoiceState {
    return this.current;
  }

  /** The requests waiting for an answer, including those raised before the call started. */
  get pendingRequests(): readonly VoiceRequest[] {
    return [...new Set(this.pending.values())];
  }

  /** Subscribes to an event; returns the unsubscribe function. */
  on<Event extends keyof VoiceEvents>(event: Event, handler: (value: VoiceEvents[Event]) => void): () => void {
    let set = this.listeners.get(event);
    if (!set) this.listeners.set(event, set = new Set());
    set.add(handler as (value: never) => void);
    return () => set!.delete(handler as (value: never) => void);
  }

  /**
   * Answers a request on the thread it was raised on, found by the answer's `requestId` (a permission's
   * `permissionId` when it has none). An answer to a request this call has not seen goes to the call's thread.
   */
  respond(input: HpdAgentResponseInput, options: RequestOptions = {}): Promise<RespondResult> {
    const id = input.requestId ?? (input.type === 'PERMISSION_RESPONSE' ? input.permissionId : undefined);
    const origin = (id ? this.pending.get(id)?.route.origin : undefined) ?? this.key;
    return this.client.api.agentInteractions.respondToAgentRequest(
      { sessionId: origin.sessionId, threadId: origin.threadId, input: { ...input, version: '1.0' } },
      options);
  }

  /** Stops the agent's turn: cancels the thread's active execution. The call goes on, and its speech stops. */
  async interrupt(options: RequestOptions = {}): Promise<void> {
    let ids = [...this.executions];
    if (ids.length === 0) {
      const active = (await this.thread.state(options)).activeExecution;
      ids = active ? [active.threadExecutionId] : [];
    }
    await Promise.all(ids.map(threadExecutionId =>
      this.client.api.executions.cancelThreadExecution({ ...this.key, threadExecutionId }, options)));
  }

  /** Hangs up and stops observing the thread. The thread keeps everything the call said. */
  async hangUp(): Promise<void> {
    await this.end();
  }

  /** @internal */
  async start(options: Omit<RealtimeAudioCallOptions, 'endpoint'>, agentId: string | undefined): Promise<void> {
    const transport = this.client.api.transport;
    const state = await this.thread.state();
    for (const { request } of state.pendingRequests) this.track(request, { origin: this.key, path: [this.key] });
    if (state.activeExecution) this.executions.add(state.activeExecution.threadExecutionId);

    // Observe first, from the thread's head, so nothing the call says is missed.
    this.observation = await this.thread.observe({
      after: { value: String(state.observedCursor.sequenceNumber ?? 0) },
      hierarchy: 'threadAndDescendants',
      onEvent: delivery => this.handle(delivery),
      onUnknownEvent: delivery => this.handle(delivery),
    });
    void this.observation.done.then(
      () => this.end(),
      error => {
        this.emit('error', error);
        void this.end();
      });

    const query = new URLSearchParams();
    if (agentId) query.set('agentId', agentId);
    const path = `/sessions/${encodeURIComponent(this.key.sessionId)}/threads/${encodeURIComponent(this.key.threadId)}/voice`;
    const own = options.headers;
    try {
      this.realtime = await RealtimeAudioCall.connect({
        ...options,
        endpoint: transport.resolveUrl(path, query),
        fetch: options.fetch ?? transport.clientFetch(),
        headers: async () => ({
          ...transport.clientHeaders(),
          ...(typeof own === 'function' ? await own() : own ?? {}),
        }),
      });
    } catch (error) {
      await this.end();
      throw error;
    }
    this.realtime.on('state', callState => this.onCallState(callState));
    this.realtime.on('error', error => this.emit('error', error));
    this.onCallState(this.realtime.state);
  }

  private get key(): ThreadKey {
    return { sessionId: this.thread.sessionId, threadId: this.thread.id };
  }

  private onCallState(state: RealtimeAudioCallState): void {
    if (state === 'connected') this.connected = true;
    if (state === 'closed' || state === 'failed') void this.end();
    else this.update();
  }

  private async end(): Promise<void> {
    if (this.ended) return;
    this.ended = true;
    this.update();
    await Promise.allSettled([this.realtime?.close(), this.observation?.close()]);
  }

  private handle(delivery: EventDelivery<HpdAgentEvent> | EventDelivery<Record<string, unknown>>): void {
    // Only what happens from the call on; the thread's history is `thread.history()`.
    if (delivery.phase !== 'live') return;
    const { route } = delivery;
    const event = delivery.event as unknown as Record<string, unknown>;
    const onThread = route.origin.sessionId === this.key.sessionId && route.origin.threadId === this.key.threadId;
    const text = typeof event.text === 'string' ? event.text : '';
    const messageId = typeof event.messageId === 'string' ? event.messageId : '';
    switch (event.type) {
      case 'USER_AUDIO_TRANSCRIPT_DELTA':
      case 'USER_AUDIO_TRANSCRIPT_COMPLETED':
        if (onThread) this.emit('transcript', { messageId, text, final: event.type === 'USER_AUDIO_TRANSCRIPT_COMPLETED', route });
        break;
      case 'TEXT_DELTA':
        if (onThread && !this.spoken.has(messageId)) {
          const sofar = (this.generated.get(messageId) ?? '') + text;
          this.generated.set(messageId, sofar);
          this.emit('text', { messageId, text: sofar, final: false, spoken: false, route });
        }
        break;
      case 'TEXT_MESSAGE_END':
        if (onThread && this.generated.has(messageId) && !this.spoken.has(messageId)) {
          this.emit('text', { messageId, text: this.generated.get(messageId)!, final: true, spoken: false, route });
          this.generated.delete(messageId);
        }
        break;
      case 'SPEECH_OUTPUT_STARTED':
        this.speaking.add(messageId);
        break;
      case 'SPEECH_OUTPUT_PROGRESS':
        this.spoken.set(messageId, text);
        this.emit('text', { messageId, text, final: false, spoken: true, route });
        break;
      case 'SPEECH_OUTPUT_COMPLETED':
      case 'SPEECH_OUTPUT_INTERRUPTED':
      case 'SPEECH_OUTPUT_FAILED': {
        this.speaking.delete(messageId);
        const heard = typeof event.heardText === 'string' ? event.heardText : this.spoken.get(messageId);
        if (heard !== undefined) this.emit('text', { messageId, text: heard, final: true, spoken: true, route });
        this.spoken.delete(messageId);
        this.generated.delete(messageId);
        break;
      }
      case 'THREAD_EXECUTION_STARTED':
        if (onThread && typeof event.threadExecutionId === 'string') this.executions.add(event.threadExecutionId);
        break;
      case 'THREAD_EXECUTION_FINISHED':
        if (onThread && typeof event.threadExecutionId === 'string') this.executions.delete(event.threadExecutionId);
        break;
      case 'PERMISSION_REQUEST':
      case 'USER_QUESTION_REQUEST':
      case 'PARENT_QUESTION_REQUEST':
      case 'CLIENT_TOOL_INVOKE_REQUEST':
        this.track(delivery.event as VoiceRequest['event'], route, true);
        break;
      case 'PERMISSION_RESPONSE':
      case 'PERMISSION_RESOLVED':
      case 'QUESTION_RESPONSE':
      case 'CLIENT_TOOL_INVOKE_OUTCOME':
        for (const key of [event.requestId, event.permissionId]) {
          if (typeof key === 'string') this.pending.delete(key);
        }
        break;
    }
    this.update();
    this.emit('event', delivery as VoiceEvent);
  }

  private track(event: VoiceRequest['event'], route: EventRoute, announce = false): void {
    const record = event as unknown as Record<string, unknown>;
    const requestId = typeof record.requestId === 'string' ? record.requestId
      : typeof record.permissionId === 'string' ? record.permissionId : undefined;
    if (!requestId) return;
    const request: VoiceRequest = { requestId, event, route };
    this.pending.set(requestId, request);
    if (typeof record.permissionId === 'string') this.pending.set(record.permissionId, request);
    if (announce) this.emit('request', request);
  }

  private update(): void {
    const next: VoiceState = this.ended ? 'ended'
      : !this.connected ? 'connecting'
        : this.speaking.size > 0 ? 'speaking'
          : this.executions.size > 0 ? 'thinking'
            : 'listening';
    if (next === this.current) return;
    this.current = next;
    this.emit('state', next);
  }

  private emit<Event extends keyof VoiceEvents>(event: Event, value: VoiceEvents[Event]): void {
    for (const handler of this.listeners.get(event) ?? []) {
      try {
        (handler as (value: VoiceEvents[Event]) => void)(value);
      } catch (error) {
        if (event !== 'error') this.emit('error', error);
      }
    }
  }
}
