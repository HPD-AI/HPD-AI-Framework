import { randomUUID } from 'node:crypto';
import { type AgentClient, type HpdAgentResponseInput, type ThreadObservation } from '@hpd-research/hpd-agent-client';
import type { AcpReader } from './acp/reader.js';
import type { AcpWriter } from './acp/writer.js';
import type { SessionRegistry } from './bridge/session.js';
import { hpdEventToAcpUpdate } from './bridge/events.js';
import { handlePermissionRequest } from './bridge/permissions.js';
import { handleClientToolInvoke, capsToToolHarnesses } from './bridge/client-tools.js';
import { handleClarificationRequest, tryResolveClarification } from './bridge/clarification.js';
import type {
  InboundMessage,
  InitializeRequest,
  SessionNewRequest,
  SessionLoadRequest,
  SessionPromptRequest,
  SessionCancelNotification,
  AcpClientCapabilities,
  JsonRpcResponse,
  JsonRpcError,
} from './types/acp.js';
import { JsonRpcErrorCode } from './types/acp.js';
import type { BridgeConfig } from './config.js';

export function createBridge(
  client: AgentClient,
  reader: AcpReader,
  writer: AcpWriter,
  sessions: SessionRegistry,
  config: BridgeConfig,
): void {
  let clientCapabilities: AcpClientCapabilities = {};

  // ── Inbound message dispatch ────────────────────────────────────────────────

  reader.onMessage((message: InboundMessage) => {
    // Responses to agent→client requests (editor replying to our outbound requests)
    if ('result' in message || ('error' in message && !('method' in message))) {
      const asResponse = message as JsonRpcResponse<unknown> | JsonRpcError;
      const id = asResponse.id;
      const error = 'error' in asResponse ? asResponse.error : undefined;
      const result = 'result' in asResponse ? asResponse.result : undefined;
      sessions.resolveOutboundRequest(id, result, error);
      return;
    }

    const req = message as { method?: string; id?: unknown };
    if (!req.method) return;

    void dispatch(message);
  });

  reader.onError((err) => {
    process.stderr.write(`ACP parse error: ${err.message}\n`);
  });

  // ── Method handlers ─────────────────────────────────────────────────────────

  async function dispatch(message: InboundMessage): Promise<void> {
    const m = message as { method?: string };
    try {
      switch (m.method) {
        case 'initialize':        return handleInitialize(message as InitializeRequest);
        case 'authenticate':      return handleAuthenticate(message as { id: unknown });
        case 'session/new':       return await handleSessionNew(message as SessionNewRequest);
        case 'session/load':      return await handleSessionLoad(message as SessionLoadRequest);
        case 'session/prompt':    return await handleSessionPrompt(message as SessionPromptRequest);
        case 'session/cancel':    return handleSessionCancel(message as SessionCancelNotification);
        case 'session/set_mode':  return handleSetMode(message as { id: unknown });
        default: {
          const withId = message as { id?: unknown };
          if (withId.id !== undefined) {
            writer.respondError(
              withId.id as import('./types/acp.js').RequestId,
              JsonRpcErrorCode.MethodNotFound,
              `Method not found: ${m.method ?? ''}`,
            );
          }
        }
      }
    } catch (err) {
      const withId = message as { id?: unknown };
      if (withId.id !== undefined) {
        writer.respondError(
          withId.id as import('./types/acp.js').RequestId,
          JsonRpcErrorCode.InternalError,
          err instanceof Error ? err.message : String(err),
        );
      }
      process.stderr.write(`Unhandled error in ${m.method ?? 'unknown'}: ${err}\n`);
    }
  }

  // ── initialize ──────────────────────────────────────────────────────────────

  function handleInitialize(req: InitializeRequest): void {
    clientCapabilities = req.params.clientCapabilities ?? {};

    writer.respondInitialize(req.id, {
      protocolVersion: req.params.protocolVersion,
      agentCapabilities: {
        loadSession: true,
        promptCapabilities: {
          image: false,
          audio: false,
          embeddedContext: true,
        },
        mcpCapabilities: {
          http: true,
          sse: false,
        },
      },
      agentInfo: {
        name: config.agentName ?? 'hpd-agent',
        title: 'HPD Agent',
        version: '0.1.0',
      },
    });
  }

  // ── authenticate ────────────────────────────────────────────────────────────

  function handleAuthenticate(req: { id: unknown }): void {
    writer.respondAuthenticate(req.id as import('./types/acp.js').RequestId);
  }

  // ── session/new ─────────────────────────────────────────────────────────────

  async function handleSessionNew(req: SessionNewRequest): Promise<void> {
    const { session: hpdSession, thread: hpdThread } = await client.sessions.create({}, { agentId: config.agentName });

    const state = sessions.create(hpdSession.id, hpdThread.id, req.params.cwd);
    writer.respondSessionNew(req.id, { sessionId: state.acpSessionId });
  }

  // ── session/load ────────────────────────────────────────────────────────────

  async function handleSessionLoad(req: SessionLoadRequest): Promise<void> {
    const hpdSessionId = req.params.sessionId;

    let session = sessions.get(hpdSessionId);

    if (!session) {
      try {
        const threads = await (await client.sessions.get(hpdSessionId)).threads.list();
        const thread = threads[0];
        if (!thread) throw new Error('No threads found');
        session = sessions.create(hpdSessionId, thread.id, req.params.cwd);
      } catch {
        writer.respondError(req.id, JsonRpcErrorCode.ResourceNotFound, `Session not found: ${hpdSessionId}`);
        return;
      }
    }

    const thread = await (await client.sessions.get(session.hpdSessionId)).threads.get(session.hpdThreadId);
    const state = await thread.state();
    const { sequenceNumber } = state.observedCursor;
    if (sequenceNumber != null && sequenceNumber > 0) {
      const controller = new AbortController();
      const roles = new Map<string, string>();
      const observation = await thread.observe({
        after: { value: '0' },
        signal: controller.signal,
        onEvent({ event, cursor }) {
          if (event.type === 'TEXT_MESSAGE_START' && (event.visibility == null || event.visibility === 0)) {
            roles.set(event.messageId, event.role);
          } else if (event.type === 'TEXT_DELTA') {
            const role = roles.get(event.messageId);
            if (role === 'user' || role === 'assistant') {
              writer.notifySessionUpdate(session.acpSessionId, {
                sessionUpdate: role === 'user' ? 'user_message_chunk' : 'agent_message_chunk',
                content: { type: 'text', text: event.text },
              });
            }
          }
          const position: unknown = (event as unknown as Record<string, unknown>).threadSequenceNumber;
          if (cursor && typeof position === 'number' && position >= sequenceNumber) controller.abort();
        },
      });
      await observation.done;
    }

    writer.respondSessionLoad(req.id);
  }

  // ── session/prompt ──────────────────────────────────────────────────────────

  async function handleSessionPrompt(req: SessionPromptRequest): Promise<void> {
    const session = sessions.get(req.params.sessionId);
    if (!session) {
      writer.respondError(req.id, JsonRpcErrorCode.ResourceNotFound, `Session not found: ${req.params.sessionId}`);
      return;
    }

    const promptText = req.params.prompt
      .filter((b): b is import('./types/acp.js').AcpTextContent => b.type === 'text')
      .map(b => b.text)
      .join('\n');

    if (tryResolveClarification(session, promptText)) {
      return;
    }

    session.pendingPromptRequestId = req.id;
    const controller = new AbortController();
    session.streamAbort = controller;
    let observation: ThreadObservation | undefined;

    try {
      const thread = await (await client.sessions.get(session.hpdSessionId)).threads.get(session.hpdThreadId);
      const state = await thread.state();
      const { sequenceNumber } = state.observedCursor;
      if (sequenceNumber == null) throw new Error('Missing thread cursor');
      // Names the prompt, so a queued prompt is found on the THREAD_EXECUTION_STARTED of the turn that answers it.
      const clientInputId = randomUUID();
      let startQueuedExecution!: (threadExecutionId: string) => void;
      const queuedExecutionStarted = new Promise<string>(resolve => { startQueuedExecution = resolve; });
      // Outcomes by execution, kept from the start of observation: an execution can finish before it is known.
      const outcomes = new Map<string, string>();
      const outcomeWaiters = new Map<string, (outcome: string) => void>();
      const finished = (threadExecutionId: string) => new Promise<string>(resolve => {
        const outcome = outcomes.get(threadExecutionId);
        if (outcome !== undefined) resolve(outcome);
        else outcomeWaiters.set(threadExecutionId, resolve);
      });
      let rejectInteraction!: (error: unknown) => void;
      const interactionFailed = new Promise<never>((_, reject) => { rejectInteraction = reject; });
      void interactionFailed.catch(() => {});
      // The runtime routes each answer to the agent that raised the request.
      const respond = (input: HpdAgentResponseInput) => thread.respond(input);

      observation = await thread.observe({
        after: { value: String(sequenceNumber) },
        signal: controller.signal,
        onEvent: ({ event }) => {
          const update = hpdEventToAcpUpdate(event);
          if (update) writer.notifySessionUpdate(session.acpSessionId, update);
        },
        handlers: {
          PERMISSION_REQUEST: ({ event }) => {
            void handlePermissionRequest(event, session, writer)
              .then(({ choiceId }) => respond({
                type: 'PERMISSION_RESPONSE', permissionId: event.permissionId, sourceName: event.sourceName, choiceId,
              })).catch(rejectInteraction);
          },
          CLIENT_TOOL_INVOKE_REQUEST: ({ event }) => {
            void handleClientToolInvoke({ ...event, arguments: { ...event.arguments } }, session, writer, clientCapabilities)
              .then(response => respond({ ...response, type: 'CLIENT_TOOL_INVOKE_OUTCOME' }))
              .catch(rejectInteraction);
          },
          USER_QUESTION_REQUEST: ({ event }) => {
            void (async () => {
              const answers: Extract<HpdAgentResponseInput, { type: 'QUESTION_RESPONSE' }>['answers'] = [];
              for (const question of event.questions) {
                const answer = await handleClarificationRequest(event.requestId, question, session, writer);
                const selected = question.options?.find(option => option.id === answer || option.label === answer);
                answers.push({
                  questionId: question.id,
                  selectedOptionIds: selected ? [selected.id] : [],
                  customText: selected ? undefined : answer,
                });
              }
              await respond({ type: 'QUESTION_RESPONSE', requestId: event.requestId, sourceName: event.sourceName,
                outcome: 'Answered', answers });
            })().catch(rejectInteraction);
          },
          THREAD_EXECUTION_STARTED: ({ event }) => {
            if (event.inputs?.some(input => input.clientInputId === clientInputId)) {
              startQueuedExecution(event.threadExecutionId);
            }
          },
          THREAD_EXECUTION_FINISHED: ({ event }) => {
            outcomes.set(event.threadExecutionId, event.outcome);
            outcomeWaiters.get(event.threadExecutionId)?.(event.outcome);
          },
        },
      });

      const observationClosed = observation.done.then((): never => {
        controller.signal.throwIfAborted();
        throw new Error('Observation closed before the execution finished');
      });
      void observationClosed.catch(() => {});

      controller.signal.throwIfAborted();
      const result = await thread.send(promptText, {
        agentId: config.agentName,
        clientInputId,
        runConfig: { tools: { clientInput: {
          clientToolHarnesses: capsToToolHarnesses(clientCapabilities),
          resetClientState: true,
        } } },
      });
      // A queued prompt waits behind another turn; its own execution starts later and names the prompt in `inputs`.
      const execution = result.execution
        ?? await thread.executions.get(
          await Promise.race([queuedExecutionStarted, interactionFailed, observationClosed]));
      session.execution = execution;
      if (controller.signal.aborted) {
        await execution.cancel();
        controller.signal.throwIfAborted();
      }
      const outcome = (await Promise.race([finished(execution.id), interactionFailed, observationClosed]))
        .toLowerCase();
      if (outcome !== 'succeeded' && outcome !== 'cancelled') throw new Error(`Execution ${outcome}`);
      writer.respondSessionPrompt(req.id, outcome === 'cancelled' ? 'cancelled' : 'end_turn');
    } catch (caught) {
      if (controller.signal.aborted || (caught instanceof Error && caught.name === 'AbortError')) {
        writer.respondSessionPrompt(req.id, 'cancelled');
      }
      else writer.respondError(req.id, JsonRpcErrorCode.InternalError,
        caught instanceof Error ? caught.message : String(caught));
    } finally {
      await observation?.close().catch(() => {});
      session.pendingPromptRequestId = null;
      session.streamAbort = null;
      session.execution = undefined;
    }
  }

  // ── session/cancel ──────────────────────────────────────────────────────────

  function handleSessionCancel(notification: SessionCancelNotification): void {
    const id = notification.params.sessionId;
    const execution = sessions.get(id)?.execution;
    sessions.cancelAll(id);
    void execution?.cancel().catch(error => process.stderr.write(`HPD execution cancellation failed: ${error}\n`));
  }

  // ── session/set_mode ────────────────────────────────────────────────────────

  function handleSetMode(req: { id: unknown }): void {
    writer.respondSessionSetMode(req.id as import('./types/acp.js').RequestId);
  }
}
