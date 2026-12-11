import { installResources } from './sdk-client-fixture.js';
import { describe, expect, it, vi } from 'vitest';
import { EventTypes, type AgentClient, type EventSubscription } from '@hpd-research/hpd-agent-client';
import { createThreadController, type ThreadEventExtension } from '../src/index.js';

type TestAgentClient = AgentClient & {
  __emit: (event: never) => Promise<void>;
  __emitUnknown: (delivery: {
    event: Record<string, unknown>;
    route: {
      origin: { sessionId: string; threadId: string };
      path: Array<{ sessionId: string; threadId: string }>;
    };
    phase: 'replay' | 'live';
    cursor?: { value: string };
  }) => Promise<void>;
};

function subscription(dispose: () => void = () => {}): EventSubscription {
  return { dispose: vi.fn(dispose) };
}

function fakeClient(): TestAgentClient {
  const handlers: Array<(event: never) => void | Promise<void>> = [];
  const unknownHandlers: Array<(delivery: never) => void | Promise<void>> = [];
  const client = {
    connected: false,
    start: vi.fn(async () => {
      client.connected = true;
    }),
    stop: vi.fn(async () => {
      client.connected = false;
    }),
    run: vi.fn(async () => {}),
    submitInput: vi.fn(async () => {}),
    respond: vi.fn(async (response: { requestId?: string }) => ({
      status: 'accepted',
      requestId: response.requestId ?? '',
      message: null,
      accepted: true,
    })),
    onAny: vi.fn((handler: (event: never) => void | Promise<void>) => {
      handlers.push(handler);
      return subscription(() => {
        const index = handlers.indexOf(handler);
        if (index >= 0) handlers.splice(index, 1);
      });
    }),
    onUnknown: vi.fn((handler: (delivery: never) => void | Promise<void>) => {
      unknownHandlers.push(handler);
      return subscription(() => {
        const index = unknownHandlers.indexOf(handler);
        if (index >= 0) unknownHandlers.splice(index, 1);
      });
    }),
    onError: vi.fn(() => subscription()),
    getThread: vi.fn(async () => null),
    getThreadState: vi.fn(async () => ({
      observedCursor: { sequenceNumber: 0 },
      activeExecution: null,
      pendingRequests: [],
    })),
    getThreadExecutions: vi.fn(async () => []),
    __emit: async (event: never) => {
      for (const handler of handlers) await handler(event);
    },
    __emitUnknown: async (delivery: never) => {
      for (const handler of unknownHandlers) await handler(delivery);
    },
  };
  return installResources(client) as unknown as TestAgentClient;
}

describe('createThreadController', () => {
  it('rehydrates and connects to the exact thread scope', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.start();

    expect(client.getThread).toHaveBeenCalledWith('s1', 'main');
    expect(client.getThreadState).toHaveBeenCalledWith('s1', 'main');
    expect(client.start).toHaveBeenCalledWith({
      sessionId: 's1',
      threadId: 'main',
      after: { sequenceNumber: 0 },
      signal: undefined,
    });
  });

  it('connects after the rehydrated head so history is projected once', async () => {
    const client = fakeClient();
    const scope = { sessionId: 's1', threadId: 'main' };
    const journal = [
      { type: EventTypes.TEXT_MESSAGE_START, messageId: 'a1', role: 'assistant', source: 'AssistantOutput', visibility: 'Transcript', threadSequenceNumber: 1, ...scope },
      { type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Hel', threadSequenceNumber: 2, ...scope },
      { type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'lo', threadSequenceNumber: 3, ...scope },
      { type: EventTypes.TEXT_MESSAGE_END, messageId: 'a1', threadSequenceNumber: 4, ...scope },
    ];
    client.getThreadState.mockResolvedValue({
      observedCursor: { sequenceNumber: 4 },
      activeExecution: null,
      pendingRequests: [],
    });
    // Like the hosted stream: every observation replays the journal after its cursor.
    client.start.mockImplementation(async ({ after }: { after: { sequenceNumber: number } }) => {
      client.connected = true;
      for (const event of journal.filter(item => item.threadSequenceNumber > after.sequenceNumber))
        await client.__emit(event as never);
    });
    const controller = createThreadController({ client, ...scope });

    await controller.start();

    expect(client.start).toHaveBeenLastCalledWith(expect.objectContaining({ after: { sequenceNumber: 4 } }));
    const assistant = controller.projection.getSnapshot().transcriptMessages.filter(message => message.id === 'a1');
    expect(assistant).toHaveLength(1);
    expect(assistant[0]?.content).toBe('Hello');
  });

  it('sends input naming no agent, so the runtime runs its default agent', async () => {
    const client = fakeClient();
    const controller = createThreadController({ client, sessionId: 's1', threadId: 'main' });

    await controller.sendMessage({ contents: [{ $type: 'text', text: 'hello' }] });

    expect(client.run).toHaveBeenCalledWith(expect.objectContaining({ sessionId: 's1', threadId: 'main' }));
    expect(client.run).not.toHaveBeenCalledWith(expect.objectContaining({ agentId: expect.anything() }));
  });

  it('sends a message to the agent running the active execution, so it joins that turn', async () => {
    const client = fakeClient();
    const controller = createThreadController({ client, runAgentId: 'agent-a', sessionId: 's1', threadId: 'main' });
    controller.projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'exec-b',
      agentId: 'agent-b',
      startedAt: '2026-01-01T00:00:00.000Z',
    });

    await controller.sendMessage({ contents: [{ $type: 'text', text: 'also check the refund' }] });

    expect(client.run).toHaveBeenCalledWith(expect.objectContaining({ agentId: 'agent-b', type: 'USER_MESSAGES_INPUT' }));
    expect(client.run).not.toHaveBeenCalledWith(expect.objectContaining({ threadExecutionId: expect.anything() }));
  });

  it('stamps sendMessage inputs with thread scope', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.sendMessage({
      contents: [{ $type: 'text', text: 'hello' }],
      additionalProperties: {
        quote: {
          text: 'selected text',
          messageId: 'message-1',
          source: 'selection',
        },
      },
    });

    expect(client.run).toHaveBeenCalledWith({
      type: 'USER_MESSAGES_INPUT',
      agentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
      messages: [{
        role: 'user',
        contents: [{ $type: 'text', text: 'hello' }],
        additionalProperties: {
          quote: {
            text: 'selected text',
            messageId: 'message-1',
            source: 'selection',
          },
        },
      }],
      runConfig: undefined,
      clientInputId: expect.any(String),
    });
  });

  it('sends structured user message contents', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.sendMessage({
      contents: [
        { $type: 'text', text: 'inspect this' },
        {
          $type: 'uri',
          uri: 'https://assets.example/content-1',
          mediaType: 'image/png',
          additionalProperties: {
            contentId: 'content-1',
            version: 'v1',
            name: 'screen.png',
            sizeBytes: 123,
          },
        },
      ],
    });

    expect(client.run).toHaveBeenCalledWith({
      type: 'USER_MESSAGES_INPUT',
      agentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
      messages: [{
        role: 'user',
        contents: [
          { $type: 'text', text: 'inspect this' },
          {
            $type: 'uri',
            uri: 'https://assets.example/content-1',
            mediaType: 'image/png',
            additionalProperties: {
              contentId: 'content-1',
              version: 'v1',
              name: 'screen.png',
              sizeBytes: 123,
            },
          },
        ],
      }],
      runConfig: undefined,
      clientInputId: expect.any(String),
    });
  });

  it('optimistically projects sent text before backend hydration', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.sendMessage({ contents: [{ $type: 'text', text: 'hello now' }] });

    expect(controller.projection.getSnapshot().transcriptMessages).toMatchObject([{
      role: 'user',
      content: 'hello now',
      streaming: false,
      placement: 'optimistic',
      clientInputId: expect.any(String),
    }]);
  });

  it('reconciles optimistic user text from durable runtime events', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.start();

    await controller.sendMessage({ contents: [{ $type: 'text', text: 'hello durable' }] });
    const input = vi.mocked(client.run).mock.calls[0][0];

    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      sessionId: 's1',
      threadId: 'main',
      messageId: 'm-user-1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      clientInputId: input.clientInputId,
    } as never);
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      sessionId: 's1',
      threadId: 'main',
      messageId: 'm-user-1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      clientInputId: input.clientInputId,
    } as never);
    await client.__emit({
      type: EventTypes.TEXT_DELTA,
      sessionId: 's1',
      threadId: 'main',
      messageId: 'm-user-1',
      text: 'hello durable',
    } as never);
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_END,
      sessionId: 's1',
      threadId: 'main',
      messageId: 'm-user-1',
    } as never);

    const snapshot = controller.projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'm-user-1',
      role: 'user',
      content: 'hello durable',
      streaming: false,
      placement: 'transcript',
      clientInputId: expect.any(String),
    }]);
    expect(snapshot.transcriptMessages[0].id.startsWith('optimistic:')).toBe(false);
    expect(snapshot.timeline).toHaveLength(1);
    expect(snapshot.timeline[0]).toMatchObject({
      type: 'message',
      message: { id: 'm-user-1' },
    });
  });

  it('sends while the thread is busy instead of blocking', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    controller.projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run-1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });

    await controller.sendMessage({ contents: [{ $type: 'text', text: 'busy submit' }] });
    expect(client.run).toHaveBeenCalledWith(expect.objectContaining({ agentId: 'agent', type: 'USER_MESSAGES_INPUT' }));
  });

  it('responds to pending client-tool requests with stamped thread scope', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    controller.projection.project({
      type: EventTypes.CLIENT_TOOL_INVOKE_REQUEST,
      requestId: 'tool-1',
      sourceName: 'HPD.Agent.ClientTools',
      toolName: 'pickFile',
      callId: 'call-1',
      arguments: { accept: 'image/*' },
      responsePolicy: 'targetedResponder',
    });

    await controller.answerClientToolRequest('tool-1', 'selected screenshot.png', {
      responderId: 'desktop',
      capabilities: ['client-tool:pickFile'],
    });

    expect(client.respond).toHaveBeenCalledWith({
      type: EventTypes.CLIENT_TOOL_INVOKE_OUTCOME,
      sessionId: 's1',
      threadId: 'main',
      requestId: 'tool-1',
      outcome: 'Completed',
      content: [{ type: 'text', text: 'selected screenshot.png' }],
      errorMessage: undefined,
      clientOperationId: undefined,
      handleKind: undefined,
      supportedOperations: undefined,
      augmentation: undefined,
      responderId: 'desktop',
      responderGroup: undefined,
      capabilities: ['client-tool:pickFile'],
    });
  });

  it('allows runtime request responses while text submission waits on a request', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    controller.projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run-1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });
    controller.projection.project({
      type: EventTypes.PERMISSION_REQUEST,
      permissionDomain: 'ToolExecution',
      choices: [{ id: 'allow_once', label: 'Allow once', kind: 'Allow' }, { id: 'deny_once', label: 'Deny', kind: 'Deny' }],
      requestId: 'p1',
      sourceName: 'permission',
      functionName: 'Bash',
      callId: 'call-1',
    });

    await controller.approve('p1');

    expect(client.respond).toHaveBeenCalledWith({
      type: EventTypes.PERMISSION_RESPONSE,
      sessionId: 's1',
      threadId: 'main',
      requestId: 'p1',
      sourceName: 'permission',
      choiceId: 'allow_once',
    });
  });

  it('keeps every question of a request and answers them together', async () => {
    const client = fakeClient();
    const controller = createThreadController({ client, runAgentId: 'agent', sessionId: 's1', threadId: 'main' });

    controller.projection.project({
      type: EventTypes.USER_QUESTION_REQUEST,
      requestId: 'q1',
      sourceName: 'questions',
      questions: [
        { id: 'tenant', text: 'Which tenant?', options: [{ id: 'prod', label: 'Production' }, { id: 'staging', label: 'Staging' }] },
        { id: 'reason', text: 'Why?' },
      ],
    });

    const [request] = controller.projection.getSnapshot().pendingRuntimeRequests;
    expect(request).toMatchObject({
      kind: 'question',
      requestEventType: EventTypes.USER_QUESTION_REQUEST,
      request: {
        requestId: 'q1',
        sourceName: 'questions',
        questions: [
          { id: 'tenant', text: 'Which tenant?', options: [{ id: 'prod', label: 'Production' }, { id: 'staging', label: 'Staging' }] },
          { id: 'reason', text: 'Why?' },
        ],
      },
    });

    await controller.answerQuestions('q1', [
      { questionId: 'tenant', selectedOptionIds: ['staging'] },
      { questionId: 'reason', selectedOptionIds: [], customText: 'A test' },
    ]);

    expect(client.respond).toHaveBeenCalledWith({
      type: 'QUESTION_RESPONSE',
      sessionId: 's1',
      threadId: 'main',
      requestId: 'q1',
      sourceName: 'questions',
      outcome: 'Answered',
      answers: [
        { questionId: 'tenant', selectedOptionIds: ['staging'] },
        { questionId: 'reason', selectedOptionIds: [], customText: 'A test' },
      ],
    });

    await controller.answerQuestion('q1', 'prod');
    expect(client.respond).toHaveBeenLastCalledWith(expect.objectContaining({
      answers: [{ questionId: 'tenant', selectedOptionIds: [], customText: 'prod' }],
    }));

    await controller.answerQuestions('q1', [], 'Dismissed');
    expect(client.respond).toHaveBeenLastCalledWith(expect.objectContaining({ outcome: 'Dismissed', answers: [] }));

    controller.projection.project({ type: 'QUESTION_RESPONSE', requestId: 'q1', sourceName: 'questions', outcome: 'Answered', answers: [] });
    expect(controller.projection.getSnapshot().pendingRuntimeRequests).toEqual([]);
    expect((await controller.answerQuestion('q1', 'late')).accepted).toBe(false);
  });

  it('removes the optimistic message when the send fails', async () => {
    const client = fakeClient();
    const controller = createThreadController({ client, sessionId: 's1', threadId: 'main' });
    vi.mocked(client.run).mockRejectedValueOnce(new Error('Not accepted'));

    await expect(controller.sendMessage({ contents: [{ $type: 'text', text: 'hello' }] })).rejects.toThrow('Not accepted');

    const snapshot = controller.projection.getSnapshot();
    expect(snapshot.transcriptMessages).toEqual([]);
    expect(snapshot.timeline).toEqual([]);
    expect(controller.projection.removeOptimisticUserMessage('missing')).toBe(false);
  });

  it('does not respond to unknown client-tool requests', async () => {
    const client = fakeClient();
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.answerClientToolRequest('missing', 'ignored');

    expect(client.run).not.toHaveBeenCalled();
  });

  it('projects only events that belong to its thread scope by default', async () => {
    const client = fakeClient() as AgentClient & {
      __emit(event: unknown): Promise<void>;
    };
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.connect();
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a0',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
    });
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      sessionId: 's1',
      threadId: 'other',
    });
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a2',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      sessionId: 's1',
      threadId: 'main',
    });

    expect(controller.projection.getSnapshot().transcriptMessages.map((message) => message.id)).toEqual(['a2']);
  });

  it('can opt into scope-less compatibility events', async () => {
    const client = fakeClient() as AgentClient & {
      __emit(event: unknown): Promise<void>;
    };
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
      allowScopeLessEvents: true,
    });

    await controller.connect();
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
    });

    expect(controller.projection.getSnapshot().transcriptMessages.map((message) => message.id)).toEqual(['a1']);
  });

  it('closes only its own thread observation', async () => {
    const client = fakeClient() as AgentClient & {
      __emit(event: unknown): Promise<void>;
    };
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    await controller.connect();
    await controller.disconnect();
    await client.__emit({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      agentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
    });

    expect(client.stop).toHaveBeenCalledOnce();
    expect(controller.projection.getSnapshot().transcriptMessages).toEqual([]);
  });

  it('projects unknown application events through thread extensions', async () => {
    const client = fakeClient();
    const extension: ThreadEventExtension<{ latest: string | null; count: number }> = {
      key: 'analysis',
      initialState: { latest: null, count: 0 },
      matches: event => event.type === 'ANALYSIS_COMPLETED',
      reduce: (state, event, context) => ({
        latest: typeof event.datasetId === 'string' ? event.datasetId : state.latest,
        count: state.count + (context.phase === 'live' ? 1 : 0),
      }),
    };
    const controller = createThreadController({
      client,
      runAgentId: 'agent',
      sessionId: 's1',
      threadId: 'main',
      extensions: [extension],
    });

    await controller.connect();
    await client.__emitUnknown({
      event: {
        type: 'ANALYSIS_COMPLETED',
        datasetId: 'dataset-42',
        sessionId: 's1',
        threadId: 'main',
      },
      route: {
        origin: { sessionId: 's1', threadId: 'main' },
        path: [{ sessionId: 's1', threadId: 'main' }],
      },
      phase: 'live',
      cursor: { value: '7' },
    });

    expect(controller.projection.getSnapshot().extensions.analysis).toEqual({
      latest: 'dataset-42',
      count: 1,
    });
  });
});
