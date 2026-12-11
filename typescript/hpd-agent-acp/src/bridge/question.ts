import type { InlineHPDAgentUserQuestionRequestEventQuestionsItem } from '@hpd-research/hpd-agent-client';
import type { AcpSessionState } from './session.js';
import type { AcpWriter } from '../acp/writer.js';

/**
 * Asks one question of a USER_QUESTION_REQUEST.
 *
 * ACP has no native question method, so we use two mechanisms:
 *
 * 1. Emit the question as an agent_message_chunk so every editor renders it.
 * 2. Include a `hpd.dev` _meta extension so editors that understand it can
 *    render a choice UI rather than plain text.
 *
 * When the next session/prompt arrives on this session and a question is
 * pending, the bridge routes that prompt as the question's answer instead of
 * starting a new stream. See the routing logic in bridge.ts.
 */
export function handleQuestionRequest(
  requestId: string,
  question: InlineHPDAgentUserQuestionRequestEventQuestionsItem,
  session: AcpSessionState,
  writer: AcpWriter,
): Promise<string> {
  return new Promise((resolve, reject) => {
    // Emit the question as a visible agent message with hpd.dev meta extension
    writer.notifySessionUpdate(session.acpSessionId, {
      sessionUpdate: 'agent_message_chunk',
      content: { type: 'text', text: question.text },
      _meta: {
        'hpd.dev': {
          type: 'question_request',
          requestId: requestId,
          options: question.options ?? [],
        },
      },
    });

    session.pendingQuestion = {
      hpdRequestId: requestId,
      resolve,
      reject,
    };
  });
}

/**
 * Called when a new session/prompt arrives on a session that has a pending
 * question. Routes the prompt text as the question's answer.
 *
 * Returns true if the prompt was consumed as an answer,
 * false if the session had no pending question (normal send).
 */
export function tryResolveQuestion(
  session: AcpSessionState,
  promptText: string,
): boolean {
  if (!session.pendingQuestion) return false;

  session.pendingQuestion.resolve(promptText);
  session.pendingQuestion = null;
  return true;
}
