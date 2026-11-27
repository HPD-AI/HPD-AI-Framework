import type { AgentEvent } from './types.js';
import type { ThreadScope } from './types.js';

export interface EventScopeOptions {
  allowScopeLess?: boolean;
}

export function eventBelongsToScope(
  event: AgentEvent,
  scope: ThreadScope,
  options: EventScopeOptions = {},
): boolean {
  const eventSessionId = 'sessionId' in event ? event.sessionId : undefined;
  const eventThreadId = 'threadId' in event ? event.threadId : undefined;

  // Any agent may run on the thread, so the event's agent does not decide its scope.
  if (!eventSessionId && !eventThreadId) {
    return options.allowScopeLess === true;
  }

  if (eventSessionId && eventSessionId !== scope.sessionId) {
    return false;
  }

  if (eventThreadId && eventThreadId !== scope.threadId) {
    return false;
  }

  return true;
}

export function withThreadScope<T extends AgentEvent>(
  event: T,
  scope: ThreadScope,
): T {
  return {
    ...event,
    sessionId: event.sessionId ?? scope.sessionId,
    threadId: event.threadId ?? scope.threadId,
  } as T;
}
