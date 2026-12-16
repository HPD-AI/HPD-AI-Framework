import { describe, expect, it } from 'vitest';
import { EventTypes, type AgentEvent } from '@hpd-research/hpd-agent-client';
import { createThreadProjection, eventBelongsToScope } from '../src/index.js';

describe('createThreadProjection', () => {
  it('projects durable subagent invocation lifecycle and child routing identity', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.SUBAGENT_INVOCATION_STARTED,
      invocationId: 'inv-1',
      parentToolCallId: 'call-1',
      childAgentId: 'reviewer-agent',
      childSessionId: 'session-1',
      childThreadId: 'child-1',
      roleName: 'Reviewer',
      mode: 'synchronous',
      timestamp: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.SUBAGENT_INVOCATION_COMPLETED,
      invocationId: 'inv-1',
      summary: 'Looks good',
      timestamp: '2026-01-01T00:00:01.000Z',
    });

    expect(projection.getSnapshot().subAgentInvocations).toEqual([{
      invocationId: 'inv-1',
      parentToolCallId: 'call-1',
      childAgentId: 'reviewer-agent',
      childSessionId: 'session-1',
      childThreadId: 'child-1',
      roleName: 'Reviewer',
      mode: 'synchronous',
      status: 'completed',
      summary: 'Looks good',
      startedAt: '2026-01-01T00:00:00.000Z',
      completedAt: '2026-01-01T00:00:01.000Z',
    }]);
  });

  it('projects message turn usage into context usage and the completed work group', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn-1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn-1',
      agentName: 'Agent',
      duration: 'PT1S',
      timestamp: '2026-01-01T00:00:01.000Z',
      usage: {
        operations: [{
          usage: {
            inputTokenCount: 900,
            outputTokenCount: 100,
            totalTokenCount: 1000,
            cachedInputTokenCount: 250,
            reasoningTokenCount: 40,
          },
        }],
      },
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.contextUsage).toMatchObject({
      turnId: 'turn-1',
      usage: {
        inputTokenCount: 900,
        outputTokenCount: 100,
        totalTokenCount: 1000,
        cachedInputTokenCount: 250,
        reasoningTokenCount: 40,
      },
    });
    expect(snapshot.workGroups[0].usage).toMatchObject({
      totalTokenCount: 1000,
    });
  });

  it('accumulates per-model-call usage and reconciles the final turn total', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn-1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.AGENT_TURN_FINISHED,
      iteration: 0,
      usage: {
        inputTokenCount: 100,
        outputTokenCount: 20,
        cachedInputTokenCount: 40,
        reasoningTokenCount: 5,
      },
    });
    projection.project({
      type: EventTypes.AGENT_TURN_FINISHED,
      iteration: 1,
      usage: {
        inputTokenCount: 200,
        outputTokenCount: 30,
        cachedInputTokenCount: 80,
        reasoningTokenCount: 10,
      },
    });

    expect(projection.getSnapshot().contextUsage?.usage).toMatchObject({
      inputTokenCount: 300,
      outputTokenCount: 50,
      cachedInputTokenCount: 120,
      reasoningTokenCount: 15,
    });

    projection.project({
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn-1',
      agentName: 'Agent',
      duration: 'PT1S',
      usage: {
        operations: [{
          usage: {
            inputTokenCount: 300,
            outputTokenCount: 50,
            totalTokenCount: 350,
            cachedInputTokenCount: 120,
            reasoningTokenCount: 15,
          },
        }],
      },
      timestamp: '2026-01-01T00:00:01.000Z',
    });

    expect(projection.getSnapshot().contextUsage?.usage.totalTokenCount).toBe(350);
    expect(projection.getSnapshot().workGroups[0].usage?.totalTokenCount).toBe(350);
  });

  it('rehydrates settled thread events through the same path as live projection', () => {
    const events: AgentEvent[] = [
      {
        type: EventTypes.TEXT_MESSAGE_START,
        messageId: 'm1',
        role: 'user',
        source: 'UserInput',
        visibility: 'Transcript',
        additionalProperties: {
          quote: {
            text: 'quoted context',
            messageId: 'source-message',
          },
        },
        timestamp: '2026-01-01T00:00:00.000Z',
      },
      {
        type: EventTypes.CONTENT_ADDED,
        messageId: 'm1',
        role: 'user',
        content: { $type: 'text', text: 'hello' },
        timestamp: '2026-01-01T00:00:00.000Z',
      },
      {
        type: EventTypes.TEXT_MESSAGE_END,
        messageId: 'm1',
        timestamp: '2026-01-01T00:00:00.000Z',
      },
      {
        type: EventTypes.TEXT_MESSAGE_START,
        messageId: 'm2',
        role: 'assistant',
        source: 'AssistantOutput',
        visibility: 'Transcript',
        timestamp: '2026-01-01T00:00:01.000Z',
      },
      {
        type: EventTypes.CONTENT_ADDED,
        messageId: 'm2',
        role: 'assistant',
        content: { $type: 'reasoning', text: 'thinking' },
        timestamp: '2026-01-01T00:00:01.000Z',
      },
      {
        type: EventTypes.CONTENT_ADDED,
        messageId: 'm2',
        role: 'assistant',
        content: { $type: 'text', text: 'hi there' },
        timestamp: '2026-01-01T00:00:01.000Z',
      },
      {
        type: EventTypes.TEXT_MESSAGE_END,
        messageId: 'm2',
        timestamp: '2026-01-01T00:00:01.000Z',
      },
    ];

    const replayed = createThreadProjection();
    const live = createThreadProjection();
    replayed.rehydrate({ events });
    for (const event of events) live.project(event);

    const snapshot = replayed.getSnapshot();
    expect(snapshot.transcriptMessages).toEqual(live.getSnapshot().transcriptMessages);
    expect(snapshot.transcriptMessages).toHaveLength(2);
    expect(snapshot.transcriptMessages[0].content).toBe('hello');
    expect(snapshot.transcriptMessages[0].additionalProperties).toEqual({
      quote: {
        text: 'quoted context',
        messageId: 'source-message',
      },
    });
    expect(snapshot.transcriptMessages[1].content).toBe('hi there');
    expect(snapshot.transcriptMessages[1].reasoning).toBe('thinking');
    expect(snapshot.timeline.map((item) => item.type)).toEqual(['message', 'message']);
    expect(snapshot.activity.streaming).toBe(false);
    expect(snapshot.canSend).toBe(true);
  });

  it('projects text deltas outside a turn into a transcript message', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'hel',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'lo',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'a1',
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages[0].content).toBe('hello');
    expect(snapshot.transcriptMessages[0].streaming).toBe(false);
    expect(snapshot.activity.streaming).toBe(false);
  });

  it('does not render hidden policy messages during live projection or rehydration', () => {
    const events = [{
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'bg1',
      role: 'system',
      source: 'BackgroundNotification',
      visibility: 'Hidden',
      persistence: 'ThreadHistory',
      additionalProperties: {
        'hpd.message.source': 'BackgroundNotification',
        'hpd.message.visibility': 'Hidden',
        'hpd.message.persistence': 'ThreadHistory',
      },
    }, {
      type: EventTypes.TEXT_DELTA,
      messageId: 'bg1',
      text: '<background-task-notifications />',
    }, {
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'bg1',
    }] satisfies AgentEvent[];

    const live = createThreadProjection();
    for (const event of events) live.project(event);

    const hydrated = createThreadProjection();
    hydrated.rehydrate({ events });

    for (const snapshot of [live.getSnapshot(), hydrated.getSnapshot()]) {
      expect(snapshot.transcriptMessages).toEqual([]);
      expect(snapshot.timeline).toEqual([]);
      expect(snapshot.workGroups).toEqual([]);
      expect(snapshot.activity.streaming).toBe(false);
    }
  });

  it('preserves message policy on projected transcript messages', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'u1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'u1',
      text: 'hello',
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'u1',
      source: 'UserInput',
      visibility: 'Transcript',
      content: 'hello',
    }]);
  });

  it('projects durable user-message events during rehydration', () => {
    const projection = createThreadProjection();

    projection.rehydrate({
      events: [{
        type: EventTypes.USER_MESSAGE,
        messageId: 'user-1',
        text: 'reload this message',
        threadSequenceNumber: 1,
        threadExecutionId: 'run-1',
        timestamp: '2026-01-01T00:00:00.000Z',
      }],
      observedCursor: { sequenceNumber: 1 },
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'user-1',
      role: 'user',
      content: 'reload this message',
      placement: 'transcript',
      source: 'UserInput',
      visibility: 'Transcript',
      persistence: 'ThreadHistory',
      streaming: false,
    }]);
    expect(snapshot.timeline).toMatchObject([{
      type: 'message',
      id: 'message:user-1',
    }]);
  });

  it('places a rehydrated user message before the work of the turn it started', () => {
    // The journal records the turn start before the user message that the turn answers.
    const events = [{
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    }, {
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:01.000Z',
    }, {
      type: EventTypes.USER_MESSAGE,
      messageId: 'user-1',
      text: 'list the files',
      timestamp: '2026-01-01T00:00:01.000Z',
    }, {
      type: EventTypes.TOOL_CALL_START,
      callId: 'tool1',
      name: 'Content',
      messageId: 'a0',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TOOL_CALL_RESULT,
      callId: 'tool1',
      result: { text: 'contents' },
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'done',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'a1',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      duration: '00:00:01',
      timestamp: '2026-01-01T00:00:02.000Z',
    }] satisfies AgentEvent[];

    const projection = createThreadProjection();
    projection.rehydrate({ events, executions: [], activeExecution: null });

    expect(projection.getSnapshot().timeline.map((item) => item.id))
      .toEqual(['message:user-1', 'timeline:turn:turn1', 'message:a1']);
  });

  it('keeps user input sent after the turn has worked after that work', () => {
    const projection = createThreadProjection();
    projection.rehydrate({
      events: [{
        type: EventTypes.MESSAGE_TURN_STARTED,
        messageTurnId: 'turn1',
        agentName: 'Agent',
        timestamp: '2026-01-01T00:00:01.000Z',
      }, {
        type: EventTypes.TOOL_CALL_START,
        callId: 'tool1',
        name: 'Content',
        messageId: 'a0',
        messageTurnId: 'turn1',
      }, {
        type: EventTypes.USER_MESSAGE,
        messageId: 'steer-1',
        text: 'only markdown files',
        timestamp: '2026-01-01T00:00:02.000Z',
      }] satisfies AgentEvent[],
      executions: [],
      activeExecution: null,
    });

    expect(projection.getSnapshot().timeline.map((item) => item.id))
      .toEqual(['timeline:turn:turn1', 'message:steer-1']);
  });

  it('replaces an optimistic user row with its durable user-message event', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'optimistic:user:1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      clientInputId: 'client-1',
      optimistic: true,
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'optimistic:user:1',
      text: 'send this once',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'optimistic:user:1',
    });
    projection.project({
      type: EventTypes.USER_MESSAGE,
      messageId: 'durable-user-1',
      text: 'send this once',
      threadSequenceNumber: 2,
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'durable-user-1',
      role: 'user',
      content: 'send this once',
      clientInputId: 'client-1',
      placement: 'transcript',
    }]);
    expect(snapshot.timeline).toHaveLength(1);
  });

  it('reconciles an optimistic user row when durable input admission events arrive', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'optimistic:user:1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      clientInputId: 'client-1',
      optimistic: true,
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'optimistic:user:1',
      text: 'what tools do you have',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'optimistic:user:1',
    });

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'm-user-1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      clientInputId: 'client-1',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'm-user-1',
      text: 'what tools do you have',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'm-user-1',
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'm-user-1',
      role: 'user',
      content: 'what tools do you have',
      placement: 'transcript',
      clientInputId: 'client-1',
      streaming: false,
    }]);
    expect(snapshot.timeline).toHaveLength(1);
    expect(snapshot.timeline[0]).toMatchObject({
      type: 'message',
      id: 'message:m-user-1',
      message: { id: 'm-user-1' },
    });
  });

  it('keeps live user input in the transcript during a running turn', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:01.000Z',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'u1',
      role: 'user',
      source: 'UserInput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'u1',
      text: 'list files',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'u1',
      messageTurnId: 'turn1',
    });

    let snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'u1',
      role: 'user',
      content: 'list files',
      placement: 'transcript',
      turnId: 'turn1',
    }]);
    expect(snapshot.workGroups[0].parts).toEqual([]);
    expect(snapshot.timeline.map((item) => item.type)).toEqual(['message', 'work']);

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'Here are the files.',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'a1',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      duration: '00:00:01',
      timestamp: '2026-01-01T00:00:02.000Z',
    });

    snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages.map((message) => message.content))
      .toEqual(['list files', 'Here are the files.']);
    expect(snapshot.timeline.map((item) => item.type)).toEqual(['message', 'work', 'message']);
  });

  it('projects durable message events live without duplicating runtime deltas', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'm1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      authorName: 'Agent',
      createdAt: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.CONTENT_ADDED,
        messageId: 'm1',
        role: 'assistant',
        content: { $type: 'text', text: 'hello' },
    });
    projection.project({
      type: EventTypes.CONTENT_ADDED,
        messageId: 'm1',
        role: 'assistant',
        content: { $type: 'text', text: 'hello' },
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'm1',
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'm1',
      role: 'assistant',
      authorName: 'Agent',
      content: 'hello',
      streaming: false,
    }]);
  });

  it('projects a turn into work, retains completed tools, and promotes final assistant text', () => {
    const projection = createThreadProjection();

    const events = [{
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    }, {
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:01.000Z',
    }, {
      type: EventTypes.REASONING_MESSAGE_START,
      messageId: 'r1',
      role: 'assistant',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.REASONING_DELTA,
      messageId: 'r1',
      text: 'thinking',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.REASONING_MESSAGE_END,
      messageId: 'r1',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'done',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TOOL_CALL_START,
      callId: 'tool1',
      name: 'ReadFile',
      messageId: 'a1',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TOOL_CALL_ARGS,
      callId: 'tool1',
      argsJson: '{"path":"README.md"}',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.TOOL_CALL_RESULT,
      callId: 'tool1',
      result: { text: 'contents' },
      messageTurnId: 'turn1',
    }] satisfies AgentEvent[];

    for (const event of events) projection.project(event);

    let snapshot = projection.getSnapshot();
    expect(snapshot.workGroups).toHaveLength(1);
    expect(snapshot.workGroups[0]).toMatchObject({
      turnId: 'turn1',
      executionId: 'run1',
      status: 'working',
    });
    expect(snapshot.workGroups[0].parts.map((part) => part.type))
      .toEqual(['reasoning', 'assistant-draft', 'tool']);
    expect(snapshot.workGroups[0].parts.find((part) => part.type === 'tool')).toMatchObject({
      tool: {
        callId: 'tool1',
        status: 'complete',
        resultText: 'contents',
        turnId: 'turn1',
        executionId: 'run1',
      },
    });
    expect(snapshot.activeTools).toHaveLength(0);
    expect(snapshot.transcriptMessages).toEqual([]);

    const completionEvents = [{
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'a1',
      messageTurnId: 'turn1',
    }, {
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      duration: '00:00:01',
      timestamp: '2026-01-01T00:00:02.000Z',
    }] satisfies AgentEvent[];

    for (const event of completionEvents) projection.project(event);

    snapshot = projection.getSnapshot();
    expect(snapshot.workGroups[0]).toMatchObject({
      status: 'worked',
      openByDefault: false,
      finalMessageId: 'a1',
    });
    expect(snapshot.transcriptMessages).toMatchObject([{
      id: 'a1',
      content: 'done',
      placement: 'final',
      turnId: 'turn1',
      executionId: 'run1',
    }]);
    expect(snapshot.timeline.map((item) => item.type)).toEqual(['work', 'message']);

    const rehydrated = createThreadProjection();
    rehydrated.rehydrate({
      events: [...events, ...completionEvents],
      executions: [],
      activeExecution: null,
    });

    expect(rehydrated.getSnapshot().timeline).toEqual(snapshot.timeline);
    expect(rehydrated.getSnapshot().workGroups).toEqual(snapshot.workGroups);
    expect(rehydrated.getSnapshot().transcriptMessages).toEqual(snapshot.transcriptMessages);
  });

  it('keeps reasoning in work when reasoning and answer share a message id', () => {
    const events = [{
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
      timestamp: '2026-01-01T00:00:00.000Z',
    }, {
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:01.000Z',
    }, {
      type: EventTypes.REASONING_MESSAGE_START,
      messageId: 'shared-message',
      role: 'assistant',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:02.000Z',
    }, {
      type: EventTypes.REASONING_DELTA,
      messageId: 'shared-message',
      text: 'private chain of thought',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:03.000Z',
    }, {
      type: EventTypes.REASONING_MESSAGE_END,
      messageId: 'shared-message',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:04.000Z',
    }, {
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'shared-message',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:05.000Z',
    }, {
      type: EventTypes.TEXT_DELTA,
      messageId: 'shared-message',
      text: 'public answer',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:06.000Z',
    }, {
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'shared-message',
      messageTurnId: 'turn1',
      timestamp: '2026-01-01T00:00:07.000Z',
    }, {
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      duration: '00:00:01',
      timestamp: '2026-01-01T00:00:08.000Z',
    }] satisfies AgentEvent[];

    const live = createThreadProjection();
    for (const event of events) live.project(event);

    const hydrated = createThreadProjection();
    hydrated.rehydrate({ events, executions: [], activeExecution: null });

    for (const snapshot of [live.getSnapshot(), hydrated.getSnapshot()]) {
      expect(snapshot.timeline.map((item) => item.type)).toEqual(['work', 'message']);
      expect(snapshot.workGroups[0]).toMatchObject({
        label: 'Agent',
        status: 'worked',
      });
      expect(snapshot.workGroups[0].parts).toMatchObject([
        { type: 'reasoning', text: 'private chain of thought' },
        { type: 'assistant-draft', message: { content: 'public answer' } },
      ]);
      expect(snapshot.transcriptMessages).toMatchObject([{
        id: 'shared-message',
        content: 'public answer',
        placement: 'final',
      }]);
      expect(snapshot.transcriptMessages[0]).not.toHaveProperty('reasoning');
    }

    expect(hydrated.getSnapshot().timeline).toEqual(live.getSnapshot().timeline);
  });

  it('preserves multiple tool call order through completion and turn collapse', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.MESSAGE_TURN_STARTED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      timestamp: '2026-01-01T00:00:01.000Z',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      messageTurnId: 'turn1',
    });

    for (let index = 1; index <= 5; index += 1) {
      projection.project({
        type: EventTypes.TOOL_CALL_START,
        callId: `tool-${index}`,
        name: 'EditFile',
        messageId: 'a1',
        messageTurnId: 'turn1',
      });
      projection.project({
        type: EventTypes.TOOL_CALL_ARGS,
        callId: `tool-${index}`,
        argsJson: JSON.stringify({ index }),
        messageTurnId: 'turn1',
      });
    }

    expect(readWorkToolIds(projection.getSnapshot().workGroups[0]))
      .toEqual(['tool-1', 'tool-2', 'tool-3', 'tool-4', 'tool-5']);
    expect(projection.getSnapshot().activeTools.map((tool) => tool.callId))
      .toEqual(['tool-1', 'tool-2', 'tool-3', 'tool-4', 'tool-5']);

    for (let index = 5; index >= 1; index -= 1) {
      projection.project({
        type: EventTypes.TOOL_CALL_RESULT,
        callId: `tool-${index}`,
        result: { text: `result ${index}` },
        messageTurnId: 'turn1',
      });
    }

    let snapshot = projection.getSnapshot();
    expect(readWorkToolIds(snapshot.workGroups[0]))
      .toEqual(['tool-1', 'tool-2', 'tool-3', 'tool-4', 'tool-5']);
    expect(readWorkToolStatuses(snapshot.workGroups[0]))
      .toEqual(['complete', 'complete', 'complete', 'complete', 'complete']);
    expect(snapshot.activeTools).toEqual([]);

    projection.project({
      type: EventTypes.TEXT_DELTA,
      messageId: 'a1',
      text: 'Finished edits',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.TEXT_MESSAGE_END,
      messageId: 'a1',
      messageTurnId: 'turn1',
    });
    projection.project({
      type: EventTypes.MESSAGE_TURN_FINISHED,
      messageTurnId: 'turn1',
      agentName: 'Agent',
      duration: '00:00:01',
      timestamp: '2026-01-01T00:00:02.000Z',
    });

    snapshot = projection.getSnapshot();
    expect(snapshot.workGroups[0].openByDefault).toBe(false);
    expect(snapshot.workGroups[0].status).toBe('worked');
    expect(readWorkToolIds(snapshot.workGroups[0]))
      .toEqual(['tool-1', 'tool-2', 'tool-3', 'tool-4', 'tool-5']);
    expect(snapshot.timeline.map((item) => item.type)).toEqual(['work', 'message']);
  });

  it('tracks pending permission requests until approval or denial events', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.PERMISSION_REQUEST,
      permissionDomain: 'ToolExecution',
      choices: [{ id: 'allow_once', label: 'Allow once', kind: 'Allow' }, { id: 'deny_once', label: 'Deny', kind: 'Deny' }],
      requestId: 'p1',
      sourceName: 'permission',
      functionName: 'Bash',
      callId: 'c1',
    });
    expect(projection.getSnapshot().pendingRuntimeRequests).toHaveLength(1);
    expect(projection.getSnapshot().pendingRuntimeRequests[0]).toMatchObject({
      id: 'p1',
      kind: 'permission',
      request: { requestId: 'p1' },
    });

    projection.project({
      type: 'PERMISSION_RESPONSE',
      requestId: 'p1',
      agentId: 'agent', domain: 'ToolExecution', decisionKind: 'Allow', decisionSource: 'UserDecision',
    });
    expect(projection.getSnapshot().pendingRuntimeRequests).toHaveLength(0);
  });

  it('hydrates durable pending requests and closes them with terminal facts', () => {
    const projection = createThreadProjection();
    projection.rehydrate({
      events: [],
      observedCursor: { sequenceNumber: 4 },
      activeExecution: null,
      pendingRequests: [{
        request: {
          type: EventTypes.PERMISSION_REQUEST,
      permissionDomain: 'ToolExecution',
      choices: [{ id: 'allow_once', label: 'Allow once', kind: 'Allow' }, { id: 'deny_once', label: 'Deny', kind: 'Deny' }],
          requestId: 'p1',
          sourceName: 'permission',
          functionName: 'Bash',
          callId: 'c1',
          threadExecutionId: 'run-1',
        },
        createdAt: '2026-01-01T00:00:00.000Z',
      }],
    });

    expect(projection.getSnapshot().pendingRuntimeRequests).toHaveLength(1);
    projection.project({
      type: EventTypes.AGENT_REQUEST_TERMINATED,
      requestId: 'p1',
      sourceName: 'permission',
      terminalKind: 'Abandoned',
      reason: 'Execution ended.',
      terminatedAt: '2026-01-01T00:01:00.000Z',
      threadExecutionId: 'run-1',
    });

    expect(projection.getSnapshot().pendingRuntimeRequests).toHaveLength(0);
  });

  it('tracks custom request events through the generic runtime request model', () => {
    const projection = createThreadProjection();

    projection.project({
      type: 'CUSTOM_REQUEST',
      requestId: 'custom-1',
      sourceName: 'custom-source',
      responsePolicy: 'targetedResponder',
      target: { responderGroup: 'reviewers' },
      visibility: 'eligibleRespondersOnly',
      timestamp: '2026-01-01T00:00:00.000Z',
    });

    expect(projection.getSnapshot().pendingRuntimeRequests[0]).toMatchObject({
      id: 'custom-1',
      kind: 'custom',
      sourceName: 'custom-source',
      requestEventType: 'CUSTOM_REQUEST',
      responsePolicy: 'targetedResponder',
      target: { responderGroup: 'reviewers' },
      visibility: 'eligibleRespondersOnly',
    });

    projection.project({
      type: 'CUSTOM_REVIEW_REQUEST',
      requestId: 'custom-2',
      sourceName: 'custom-source',
      responsePolicy: 'firstValidResponseWins',
      visibility: 'allObservers',
      prompt: 'Approve this custom operation?',
    });

    expect(projection.getSnapshot().pendingRuntimeRequests[1]).toMatchObject({
      id: 'custom-2',
      kind: 'custom',
      sourceName: 'custom-source',
      requestEventType: 'CUSTOM_REVIEW_REQUEST',
      responsePolicy: 'firstValidResponseWins',
      visibility: 'allObservers',
      event: {
        prompt: 'Approve this custom operation?',
      },
    });
  });

  it('tracks thread execution lifecycle', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
      sessionId: 's1',
      threadId: 'main',
    });
    expect(projection.getSnapshot().threadExecution?.status).toBe('active');
    expect(projection.getSnapshot().activity.streaming).toBe(true);

    projection.project({
      type: EventTypes.THREAD_EXECUTION_FINISHED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      outcome: 'Succeeded',
      finishedAt: '2026-01-01T00:00:02.000Z',
      sessionId: 's1',
      threadId: 'main',
    });
    expect(projection.getSnapshot().threadExecution?.status).toBe('succeeded');
    expect(projection.getSnapshot().activity.streaming).toBe(false);
  });

  it('projects generic wire-level error events', () => {
    const projection = createThreadProjection();

    projection.project({
      type: 'CUSTOM_DOMAIN_ERROR',
      isError: true,
      errorMessage: 'custom failure',
      sessionId: 's1',
      threadId: 'main',
    });

    expect(projection.getSnapshot().error).toBe('custom failure');
    expect(projection.getSnapshot().canSend).toBe(false);
  });

  it('rehydrates interrupted thread executions without marking the thread as streaming', () => {
    const projection = createThreadProjection();

    projection.rehydrate({
      events: [],
      executions: [{
        threadExecutionId: 'run1',
        agentId: 'agent',
        sessionId: 's1',
        threadId: 'main',
        status: 'interrupted',
        startedAt: '2026-01-01T00:00:00.000Z',
        finishedAt: null,
        error: null,
        operations: [],
      }],
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.threadExecution?.status).toBe('interrupted');
    expect(snapshot.activity.streaming).toBe(false);
    expect(snapshot.canSend).toBe(true);
  });

  it('allows a new message after the user cancels an active execution', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });
    projection.project({
      type: EventTypes.THREAD_EXECUTION_FINISHED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      outcome: 'Cancelled',
      finishedAt: '2026-01-01T00:00:01.000Z',
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.threadExecution?.status).toBe('cancelled');
    expect(snapshot.activity.status).toBe('cancelled');
    expect(snapshot.canSend).toBe(true);
  });

  it('rehydrates background operation details from thread executions', () => {
    const projection = createThreadProjection();

    projection.rehydrate({
      events: [],
      activeExecution: {
        threadExecutionId: 'run1',
        agentId: 'agent',
        sessionId: 's1',
        threadId: 'main',
        status: 'active',
        startedAt: '2026-01-01T00:00:00.000Z',
        finishedAt: null,
        error: null,
        operations: [{
          operationId: 'op1',
          name: 'Long task',
          sourceKind: 'Provider',
          providerStatus: 'InProgress',
          observationStatus: 'Observed',
          controlKind: 'Background',
          controlCapabilities: 'Status, Read, Stop',
          controlHandleId: 'handle1',
          version: 1,
          registeredAt: '2026-01-01T00:00:00.000Z',
          startedAt: '2026-01-01T00:00:01.000Z',
          updatedAt: '2026-01-01T00:00:02.000Z',
        }],
      },
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.threadExecution?.status).toBe('active');
    expect(snapshot.threadExecution?.operations).toHaveLength(1);
    expect(snapshot.threadExecution?.operations?.[0]?.controlHandleId).toBe('handle1');
    expect(snapshot.threadExecution?.operations?.[0]?.providerStatus).toBe('InProgress');
    expect(snapshot.activity.streaming).toBe(true);
  });
});

function readWorkToolIds(work: ReturnType<ReturnType<typeof createThreadProjection>['getSnapshot']>['workGroups'][number]): string[] {
  return work.parts
    .filter((part) => part.type === 'tool')
    .map((part) => part.tool.callId);
}

describe('reading a thread again', () => {
  it('replaces live text with the stored delta a reconnect reads, instead of appending it', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      threadSequenceNumber: 2,
    });
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Hello ' });
    expect(projection.getSnapshot().transcriptMessages[0]?.content).toBe('Hello ');

    // The reader resumes after the start; the journal holds the finished message as one stored delta.
    projection.project(
      { type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Hello world', threadSequenceNumber: 3 },
      { phase: 'replay' });
    projection.project({ type: EventTypes.TEXT_MESSAGE_END, messageId: 'a1', threadSequenceNumber: 4 }, { phase: 'replay' });

    const [message] = projection.getSnapshot().transcriptMessages;
    expect(message).toMatchObject({ id: 'a1', content: 'Hello world', streaming: false });
    expect(message?.contents).toEqual([{ $type: 'text', text: 'Hello world' }]);
    expect(projection.getSnapshot().transcriptMessages).toHaveLength(1);
  });

  it('appends stored deltas to text that was itself stored', () => {
    const projection = createThreadProjection();

    projection.project({
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      threadSequenceNumber: 1,
    });
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Hel', threadSequenceNumber: 2 });
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'lo', threadSequenceNumber: 3 });

    expect(projection.getSnapshot().transcriptMessages[0]?.content).toBe('Hello');
  });

  it('resets the text of a message that starts again and keeps its tool calls', () => {
    const projection = createThreadProjection();
    const turn = { messageTurnId: 'turn1' };
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', agentName: 'Agent' });
    const start = {
      type: EventTypes.TEXT_MESSAGE_START,
      messageId: 'a1',
      role: 'assistant',
      source: 'AssistantOutput',
      visibility: 'Transcript',
      ...turn,
    } satisfies AgentEvent;
    projection.project(start);
    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Reading', ...turn });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 'tool1', name: 'ReadFile', messageId: 'a1', ...turn });

    // Read again from its start after a reconnect: its text comes again.
    projection.project(start);
    let draft = projection.getSnapshot().workGroups[0]?.parts.find((part) => part.type === 'assistant-draft');
    expect(draft).toMatchObject({ message: { id: 'a1', content: '', streaming: true, toolCalls: [{ callId: 'tool1' }] } });

    projection.project({ type: EventTypes.TEXT_DELTA, messageId: 'a1', text: 'Reading', ...turn });
    draft = projection.getSnapshot().workGroups[0]?.parts.find((part) => part.type === 'assistant-draft');
    expect(draft).toMatchObject({ message: { content: 'Reading', toolCalls: [{ callId: 'tool1', name: 'ReadFile' }] } });
    expect(projection.getSnapshot().workGroups[0]?.parts.map((part) => part.type)).toEqual(['assistant-draft', 'tool']);
  });
});

describe('a run that ends after its turn', () => {
  it('keeps the outcome of a turn that already ended when the execution fails or is stopped', () => {
    const projection = createThreadProjection();
    projection.project({
      type: EventTypes.THREAD_EXECUTION_STARTED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      startedAt: '2026-01-01T00:00:00.000Z',
    });
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', agentName: 'Agent' });
    projection.project({
      type: EventTypes.MESSAGE_TURN_ERROR,
      messageTurnId: 'turn1',
      errorMessage: 'The model refused.',
      timestamp: '2026-01-01T00:00:01.000Z',
    } as never);
    const ended = projection.getSnapshot().workGroups[0];
    expect(ended).toMatchObject({ status: 'failed', error: 'The model refused.' });

    projection.project({
      type: EventTypes.THREAD_EXECUTION_FINISHED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      outcome: 'Cancelled',
      finishedAt: '2026-01-01T00:00:05.000Z',
      error: { type: 'OperationCanceledException', message: 'Stopped' },
    });

    const snapshot = projection.getSnapshot();
    expect(snapshot.workGroups[0]).toEqual(ended);
    expect(snapshot.threadExecution?.status).toBe('cancelled');
  });

  it('still ends a turn that is running when the execution fails', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', agentName: 'Agent' });
    projection.project({
      type: EventTypes.THREAD_EXECUTION_FINISHED,
      threadExecutionId: 'run1',
      agentId: 'agent',
      outcome: 'Failed',
      finishedAt: '2026-01-01T00:00:05.000Z',
      error: { type: 'Exception', message: 'Boom' },
    });

    expect(projection.getSnapshot().workGroups[0]).toMatchObject({ status: 'failed', error: 'Boom' });
  });
});

describe('tool results that failed', () => {
  it('does not mark a denied call as an error', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', agentName: 'Agent' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 'd', name: 'rm', messageId: 'a1', messageTurnId: 'turn1' });
    projection.project({ type: EventTypes.TOOL_CALL_RESULT, callId: 'd', result: { text: 'Denied' }, disposition: 'Denied', messageTurnId: 'turn1' });
    expect(readWorkToolStatuses(projection.getSnapshot().workGroups[0]!)).toEqual(['complete']);
  });

  it('marks a call whose function threw as an error, and keeps it so after TOOL_CALL_END', () => {
    const projection = createThreadProjection();
    projection.project({ type: EventTypes.MESSAGE_TURN_STARTED, messageTurnId: 'turn1', agentName: 'Agent' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 'ok', name: 'add', messageId: 'a1', messageTurnId: 'turn1' });
    projection.project({ type: EventTypes.TOOL_CALL_START, callId: 'bad', name: 'divide', messageId: 'a1', messageTurnId: 'turn1' });
    projection.project({ type: EventTypes.TOOL_CALL_RESULT, callId: 'ok', result: { text: '3' }, messageTurnId: 'turn1' });
    projection.project({
      type: EventTypes.TOOL_CALL_RESULT,
      callId: 'bad',
      result: { text: "Error invoking function 'divide': Cannot divide by zero." },
      disposition: 'Failed',
      messageTurnId: 'turn1',
    });
    projection.project({ type: EventTypes.TOOL_CALL_END, callId: 'bad', messageId: 'a1', name: 'divide', argsJson: '{}', messageTurnId: 'turn1' });

    const work = projection.getSnapshot().workGroups[0]!;
    expect(readWorkToolStatuses(work)).toEqual(['complete', 'error']);
    const failed = work.parts.find((part) => part.type === 'tool' && part.tool.callId === 'bad');
    expect(failed?.type === 'tool' && failed.tool.error).toBe("Error invoking function 'divide': Cannot divide by zero.");
  });
});

function readWorkToolStatuses(work: ReturnType<ReturnType<typeof createThreadProjection>['getSnapshot']>['workGroups'][number]): string[] {
  return work.parts
    .filter((part) => part.type === 'tool')
    .map((part) => part.tool.status);
}

describe('eventBelongsToScope', () => {
  it('matches events scoped to the same session and thread', () => {
    expect(eventBelongsToScope(
      { type: EventTypes.TEXT_DELTA, messageId: 'm1', text: 'x', sessionId: 's1', threadId: 'main' },
      { sessionId: 's1', threadId: 'main' },
    )).toBe(true);
  });

  it('rejects events scoped to another thread', () => {
    expect(eventBelongsToScope(
      { type: EventTypes.TEXT_DELTA, messageId: 'm1', text: 'x', sessionId: 's1', threadId: 'other' },
      { sessionId: 's1', threadId: 'main' },
    )).toBe(false);
  });

  it('keeps events another agent produced on the same thread', () => {
    expect(eventBelongsToScope(
      { type: EventTypes.THREAD_EXECUTION_STARTED, threadExecutionId: 'r2', agentId: 'a2', startedAt: 'now', sessionId: 's1', threadId: 'main' },
      { sessionId: 's1', threadId: 'main' },
    )).toBe(true);
  });

  it('requires an explicit option for scope-less events', () => {
    const event = { type: EventTypes.TEXT_DELTA, messageId: 'm1', text: 'x' };
    const scope = { sessionId: 's1', threadId: 'main' };

    expect(eventBelongsToScope(event, scope)).toBe(false);
    expect(eventBelongsToScope(event, scope, { allowScopeLess: true })).toBe(true);
  });
});
