/**
 * Unit tests for bridge/question.ts — USER_QUESTION_REQUEST handling.
 *
 * What these tests cover:
 *   handleQuestionRequest emits one question of the request as an
 *   agent_message_chunk with hpd.dev _meta extension and parks the promise
 *   resolver on the session.
 *   tryResolveQuestion routes the next session/prompt as the answer,
 *   resolves the promise, clears pendingQuestion, and returns true.
 *   When no question is pending, tryResolveQuestion returns false.
 *
 * Test type: unit — AcpWriter replaced by a mock that captures calls;
 * no network or HPD server involved.
 */

import { describe, it, expect, vi } from 'vitest';
import { PassThrough } from 'node:stream';
import type { HPDAgentUserQuestionRequestEvent } from '@hpd-research/hpd-agent-client';
import { handleQuestionRequest, tryResolveQuestion } from '../../src/bridge/question.js';
import { AcpWriter } from '../../src/acp/writer.js';
import { SessionRegistry } from '../../src/bridge/session.js';

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function makeWriter() {
  const out = new PassThrough();
  return new AcpWriter(out);
}

function makeSession() {
  const registry = new SessionRegistry();
  return registry.create('hpd-1', 'thread-1', '/cwd');
}

function makeQuestionEvent(
  overrides?: Partial<{ text: string; requestId: string; options: string[] }>,
): HPDAgentUserQuestionRequestEvent {
  return {
    type: 'USER_QUESTION_REQUEST',
    requestId: overrides?.requestId ?? 'q-1',
    sourceName: 'QuestionToolHarness',
    questions: [{
      id: 'approach',
      text: overrides?.text ?? 'Which approach?',
      options: (overrides?.options ?? ['Option A', 'Option B']).map(label => ({ id: label, label })),
    }],
  };
}

/** Asks the request's first question, as the bridge does for each question in turn. */
function askFirstQuestion(
  event: HPDAgentUserQuestionRequestEvent,
  session: ReturnType<typeof makeSession>,
  writer: AcpWriter,
) {
  return handleQuestionRequest(event.requestId, event.questions[0]!, session, writer);
}

// ---------------------------------------------------------------------------
// Tests
// ---------------------------------------------------------------------------

describe('handleQuestionRequest', () => {
  it('emits agent_message_chunk with the question text', () => {
    const writer = makeWriter();
    const session = makeSession();
    const spy = vi.spyOn(writer, 'notifySessionUpdate');

    askFirstQuestion(makeQuestionEvent({ text: 'Which approach?' }), session, writer);

    expect(spy).toHaveBeenCalledOnce();
    const update = spy.mock.calls[0]![1] as any;
    expect(update.sessionUpdate).toBe('agent_message_chunk');
    expect(update.content.text).toBe('Which approach?');
  });

  it('includes hpd.dev _meta extension with question_request type', () => {
    const writer = makeWriter();
    const session = makeSession();
    const spy = vi.spyOn(writer, 'notifySessionUpdate');

    askFirstQuestion(makeQuestionEvent({ requestId: 'q-42' }), session, writer);

    const update = spy.mock.calls[0]![1] as any;
    const meta = update._meta?.['hpd.dev'];
    expect(meta?.type).toBe('question_request');
    expect(meta?.requestId).toBe('q-42');
  });

  it('includes options array in the _meta extension', () => {
    const writer = makeWriter();
    const session = makeSession();
    const spy = vi.spyOn(writer, 'notifySessionUpdate');

    askFirstQuestion(
      makeQuestionEvent({ options: ['A', 'B', 'C'] }),
      session,
      writer,
    );

    const update = spy.mock.calls[0]![1] as any;
    expect(update._meta?.['hpd.dev']?.options).toEqual(['A', 'B', 'C'].map(label => ({ id: label, label })));
  });

  it('sets pendingQuestion on the session', () => {
    const writer = makeWriter();
    const session = makeSession();

    askFirstQuestion(makeQuestionEvent({ requestId: 'q-1' }), session, writer);

    expect(session.pendingQuestion).not.toBeNull();
    expect(session.pendingQuestion!.hpdRequestId).toBe('q-1');
  });

  it('notifies with the correct sessionId', () => {
    const writer = makeWriter();
    const session = makeSession();
    const spy = vi.spyOn(writer, 'notifySessionUpdate');

    askFirstQuestion(makeQuestionEvent(), session, writer);

    expect(spy.mock.calls[0]![0]).toBe('hpd-1');
  });
});

describe('tryResolveQuestion', () => {
  it('returns true and resolves the promise when a question is pending', async () => {
    const writer = makeWriter();
    const session = makeSession();

    const promise = askFirstQuestion(makeQuestionEvent(), session, writer);
    const resolved = tryResolveQuestion(session, 'my answer');

    expect(resolved).toBe(true);
    const answer = await promise;
    expect(answer).toBe('my answer');
  });

  it('clears pendingQuestion after resolving', async () => {
    const writer = makeWriter();
    const session = makeSession();

    const promise = askFirstQuestion(makeQuestionEvent(), session, writer);
    tryResolveQuestion(session, 'answer');
    await promise;

    expect(session.pendingQuestion).toBeNull();
  });

  it('returns false when no question is pending', () => {
    const session = makeSession();

    const resolved = tryResolveQuestion(session, 'anything');

    expect(resolved).toBe(false);
  });

  it('does not call resolve when no question is pending', () => {
    const session = makeSession();
    // pendingQuestion is null by default — should not throw
    expect(() => tryResolveQuestion(session, 'text')).not.toThrow();
  });
});
