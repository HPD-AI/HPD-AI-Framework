import { flushSync, mount, unmount } from 'svelte';
import { describe, expect, it, vi } from 'vitest';
import type {
  RuntimeRequest,
  ThreadProjectionSnapshot,
} from '@hpd-research/hpd-agent-headless-ui';
import {
  RuntimeRequest as RuntimeRequestComponent,
  ThreadRuntimeRequests,
  type ThreadState,
  type ThreadStateSnapshot,
} from '../src/index.js';
import RuntimeRequestSnippetHarness from './fixtures/runtime-request-snippet-harness.svelte';

function mountTarget(): HTMLElement {
  const target = document.createElement('div');
  document.body.append(target);
  return target;
}

function projection(requests: RuntimeRequest[] = []): ThreadProjectionSnapshot {
  const activity = {
    status: requests.length === 0 ? 'idle' as const : 'requesting' as const,
    streaming: requests.length > 0,
    reasoning: false,
    activeToolCount: 0,
    pendingRequestCount: requests.length,
  };
  return {
    thread: null,
    timeline: [],
    workGroups: [],
    transcriptMessages: [],
    activeTools: [],
    pendingRuntimeRequests: requests,
    threadExecution: null,
    activity,
    currentTurnId: null,
    currentExecutionId: null,
    error: null,
    canSend: requests.length === 0,
  };
}

function snapshot(requests: RuntimeRequest[] = []): ThreadStateSnapshot {
  const projectionSnapshot = projection(requests);
  return {
    projection: projectionSnapshot,
    timeline: [],
    workGroups: [],
    transcriptMessages: [],
    activity: projectionSnapshot.activity,
    activeTools: [],
    pendingRuntimeRequests: requests,
    textSubmissionState: requests.length === 0
      ? { canSubmit: true, reason: null }
      : { canSubmit: false, reason: 'runtime-request' },
    canSubmitText: requests.length === 0,
    loading: false,
    connected: true,
    error: null,
  };
}

function fakeThread(initialSnapshot: ThreadStateSnapshot = snapshot()): ThreadState & {
  approve: ReturnType<typeof vi.fn>;
  answerQuestion: ReturnType<typeof vi.fn>;
  answerQuestions: ReturnType<typeof vi.fn>;
  deny: ReturnType<typeof vi.fn>;
  emit(nextSnapshot: ThreadStateSnapshot): void;
  respond: ReturnType<typeof vi.fn>;
  answerClientToolRequest: ReturnType<typeof vi.fn>;
} {
  let current = initialSnapshot;
  const subscribers = new Set<(value: ThreadStateSnapshot) => void>();
  const thread = {
    controller: {} as ThreadState['controller'],
    subscribe(run: (value: ThreadStateSnapshot) => void) {
      subscribers.add(run);
      run(current);
      return () => {
        subscribers.delete(run);
      };
    },
    getSnapshot: () => current,
    clearError: () => {},
    start: vi.fn(async () => {}),
    rehydrate: vi.fn(async () => {}),
    connect: vi.fn(async () => {}),
    disconnect: vi.fn(async () => {}),
    dispose: vi.fn(async () => {}),
    sendMessage: vi.fn(async () => {}),
    run: vi.fn(async () => undefined),
    respond: vi.fn(async () => undefined),
    interrupt: vi.fn(async () => {}),
    approve: vi.fn(async () => undefined),
    deny: vi.fn(async () => undefined),
    answerQuestion: vi.fn(async () => undefined),
    answerQuestions: vi.fn(async () => undefined),
    answerClientToolRequest: vi.fn(async () => undefined),
    emit(nextSnapshot: ThreadStateSnapshot) {
      current = nextSnapshot;
      for (const subscriber of subscribers) subscriber(current);
    },
  };
  return thread as ThreadState & {
    approve: ReturnType<typeof vi.fn>;
    answerQuestion: ReturnType<typeof vi.fn>;
    answerQuestions: ReturnType<typeof vi.fn>;
    deny: ReturnType<typeof vi.fn>;
    emit(nextSnapshot: ThreadStateSnapshot): void;
    respond: ReturnType<typeof vi.fn>;
    answerClientToolRequest: ReturnType<typeof vi.fn>;
  };
}

function permissionRequest(): RuntimeRequest {
  return {
    id: 'perm-1',
    kind: 'permission',
    sourceName: 'PermissionMiddleware',
    requestEventType: 'PERMISSION_REQUEST',
    expectedResponseEventType: 'PERMISSION_RESPONSE',
    request: {
      requestId: 'perm-1',
      permissionDomain: 'ToolExecution',
      choices: [{ id: 'allow_once', label: 'Allow once', kind: 'Allow' }, { id: 'deny_once', label: 'Deny', kind: 'Deny' }],
      sourceName: 'PermissionMiddleware',
      authority: 'Bash',
      reason: 'Run a command',
      callId: 'call-1',
      functionName: 'run_command',
      action: 'run',
      arguments: { command: 'npm test' },
    },
  };
}

function questionRequest(): RuntimeRequest {
  return {
    id: 'question-1',
    kind: 'question',
    sourceName: 'QuestionToolHarness',
    requestEventType: 'USER_QUESTION_REQUEST',
    expectedResponseEventType: 'QUESTION_RESPONSE',
    request: {
      requestId: 'question-1',
      sourceName: 'QuestionToolHarness',
      questions: [
        {
          id: 'tenant',
          text: 'Which tenant?',
          options: [{ id: 'dev', label: 'dev' }, { id: 'prod', label: 'prod' }],
        },
        {
          id: 'checks',
          text: 'Which checks?',
          multiple: true,
          options: [{ id: 'lint', label: 'lint' }, { id: 'test', label: 'test' }],
        },
        { id: 'reason', text: 'Why now?' },
      ],
    },
  };
}

function clientToolRequest(): RuntimeRequest {
  return {
    id: 'tool-1',
    kind: 'client-tool',
    sourceName: 'HPD.Agent.ClientTools',
    requestEventType: 'CLIENT_TOOL_INVOKE_REQUEST',
    expectedResponseEventType: 'CLIENT_TOOL_INVOKE_OUTCOME',
    responsePolicy: 'targetedResponder',
    visibility: 'allObservers',
    request: {
      requestId: 'tool-1',
      sourceName: 'HPD.Agent.ClientTools',
      toolName: 'pickFile',
      callId: 'call-2',
      description: 'Pick a file',
      arguments: { accept: 'image/*' },
    },
  };
}

function customRequest(): RuntimeRequest {
  return {
    id: 'custom-1',
    kind: 'custom',
    sourceName: 'custom-source',
    requestEventType: 'CUSTOM_REVIEW_REQUEST',
    expectedResponseEventType: 'CUSTOM_REVIEW_RESPONSE',
    responsePolicy: 'firstValidResponseWins',
    visibility: 'allObservers',
    event: {
      type: 'CUSTOM_REVIEW_REQUEST',
      requestId: 'custom-1',
      sourceName: 'custom-source',
      prompt: 'Review this custom request',
    },
  };
}

function setValue(control: HTMLInputElement | HTMLTextAreaElement, value: string): void {
  control.value = value;
  control.dispatchEvent(new InputEvent('input', { bubbles: true }));
  flushSync();
}

async function tick(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
  flushSync();
}

describe('RuntimeRequest', () => {
  it('renders a permission request and sends the selected choices', async () => {
    const target = mountTarget();
    const thread = fakeThread();
    const onDeny = vi.fn();
    const component = mount(RuntimeRequestComponent, {
      target,
      props: {
        item: permissionRequest(),
        onDeny,
        thread,
      },
    });

    expect(target.querySelector('[data-hpd-runtime-request]')).not.toBeNull();
    expect(target.querySelector('[data-request-kind="permission"]')).not.toBeNull();
    expect(target.textContent).toContain('Run a command');
    expect(target.querySelector('[data-hpd-runtime-request-function]')?.textContent)
      .toContain('run_command');
    expect(target.querySelector('[data-hpd-runtime-request-arguments]')?.textContent)
      .toContain('npm test');

    const input = target.querySelector('input') as HTMLInputElement;
    setValue(input, 'too risky');
    (target.querySelector('[data-hpd-runtime-request-deny]') as HTMLButtonElement).click();
    await tick();
    expect(thread.respond).toHaveBeenCalledWith({
      type: 'PERMISSION_RESPONSE',
      requestId: 'perm-1',
      sourceName: 'PermissionMiddleware',
      choiceId: 'deny_once',
      feedback: 'too risky',
    });
    expect(onDeny).toHaveBeenCalledWith({ item: permissionRequest(), reason: 'too risky' });

    (target.querySelector('[data-hpd-runtime-request-approve]') as HTMLButtonElement).click();
    await tick();
    expect(thread.respond).toHaveBeenLastCalledWith({
      type: 'PERMISSION_RESPONSE',
      requestId: 'perm-1',
      sourceName: 'PermissionMiddleware',
      choiceId: 'allow_once',
      feedback: undefined,
    });

    await unmount(component);
    target.remove();
  });

  it('renders every question and submits all answers as one response', async () => {
    const target = mountTarget();
    const thread = fakeThread();
    const onAnswer = vi.fn();
    const component = mount(RuntimeRequestComponent, {
      target,
      props: {
        item: questionRequest(),
        onAnswer,
        thread,
      },
    });

    const questions = Array.from(target.querySelectorAll<HTMLElement>('[data-hpd-runtime-request-question]'));
    expect(questions.map((question) => question.dataset.questionId)).toEqual(['tenant', 'checks', 'reason']);
    const option = (questionId: string, optionId: string) => target.querySelector<HTMLButtonElement>(
      `[data-question-id="${questionId}"] [data-option-id="${optionId}"]`)!;
    const submit = target.querySelector<HTMLButtonElement>('[data-hpd-runtime-request-submit]')!;
    const submitForm = () => (target.querySelector('form') as HTMLFormElement)
      .dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true }));

    // A single-choice question keeps the last option picked; a multiple-choice one keeps them all.
    option('tenant', 'dev').click();
    option('tenant', 'prod').click();
    option('checks', 'lint').click();
    option('checks', 'test').click();
    flushSync();
    expect(option('tenant', 'dev').getAttribute('aria-pressed')).toBe('false');
    expect(option('tenant', 'prod').getAttribute('aria-pressed')).toBe('true');
    expect(option('checks', 'test').getAttribute('aria-pressed')).toBe('true');

    // Not every question is answered yet.
    expect(submit.disabled).toBe(true);
    submitForm();
    await tick();
    expect(thread.answerQuestions).not.toHaveBeenCalled();

    const otherAnswers = target.querySelectorAll<HTMLInputElement>('[data-hpd-runtime-request-field] input');
    expect(otherAnswers).toHaveLength(3);
    setValue(otherAnswers[0]!, ' staging too ');
    setValue(otherAnswers[2]!, 'Release check');
    expect(submit.disabled).toBe(false);
    submitForm();
    await tick();

    const answers = [
      { questionId: 'tenant', selectedOptionIds: ['prod'], customText: 'staging too' },
      { questionId: 'checks', selectedOptionIds: ['lint', 'test'] },
      { questionId: 'reason', selectedOptionIds: [], customText: 'Release check' },
    ];
    expect(thread.answerQuestions).toHaveBeenCalledTimes(1);
    expect(thread.answerQuestions).toHaveBeenCalledWith('question-1', answers, undefined);
    expect(onAnswer).toHaveBeenCalledWith({ item: questionRequest(), answers, outcome: 'Answered' });

    await unmount(component);
    target.remove();
  });

  it('submits client-tool responses', async () => {
    const target = mountTarget();
    const thread = fakeThread();
    const component = mount(RuntimeRequestComponent, {
      target,
      props: {
        item: clientToolRequest(),
        thread,
      },
    });

    const textarea = target.querySelector('textarea') as HTMLTextAreaElement;
    setValue(textarea, 'selected file');
    (target.querySelector('form') as HTMLFormElement)
      .dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true }));
    await tick();

    expect(thread.answerClientToolRequest).toHaveBeenCalledWith('tool-1', 'selected file', undefined);

    await unmount(component);
    target.remove();
  });

  it('submits custom request responses through the generic respond path', async () => {
    const target = mountTarget();
    const thread = fakeThread();
    const component = mount(RuntimeRequestComponent, {
      target,
      props: {
        item: customRequest(),
        thread,
      },
    });

    const textarea = target.querySelector('textarea') as HTMLTextAreaElement;
    setValue(textarea, 'approved');
    (target.querySelector('form') as HTMLFormElement)
      .dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true }));
    await tick();

    expect(thread.respond).toHaveBeenCalledWith({
      type: 'CUSTOM_REVIEW_RESPONSE',
      requestId: 'custom-1',
      sourceName: 'custom-source',
      value: 'approved',
    });

    await unmount(component);
    target.remove();
  });

  it('supports named kind snippets', async () => {
    const target = mountTarget();
    const thread = fakeThread();
    const component = mount(RuntimeRequestSnippetHarness, {
      target,
      props: {
        item: permissionRequest(),
        thread,
      },
    });

    target.querySelector<HTMLButtonElement>('[data-testid="snippet-approve"]')?.click();
    await tick();

    expect(thread.approve).toHaveBeenCalledWith('perm-1', 'allow-once');
    expect(target.querySelector('[data-kind-prop="permission"]')).not.toBeNull();

    await unmount(component);
    target.remove();
  });
});

describe('ThreadRuntimeRequests', () => {
  it('renders static requests and an empty state', async () => {
    const target = mountTarget();
    const component = mount(ThreadRuntimeRequests, {
      target,
      props: {
        requests: [permissionRequest(), customRequest()],
      },
    });

    expect(target.querySelectorAll('[data-hpd-runtime-request]')).toHaveLength(2);
    expect(target.querySelector('[data-hpd-thread-runtime-requests]')).not.toBeNull();

    await unmount(component);

    const empty = mount(ThreadRuntimeRequests, {
      target,
      props: {
        requests: [],
      },
    });
    expect(target.querySelector('[data-hpd-thread-runtime-requests]')?.getAttribute('data-empty')).toBe('');

    await unmount(empty);
    target.remove();
  });

  it('subscribes to ThreadState pending runtime requests', async () => {
    const target = mountTarget();
    const thread = fakeThread(snapshot([permissionRequest()]));
    const component = mount(ThreadRuntimeRequests, {
      target,
      props: {
        thread,
      },
    });
    flushSync();

    expect(target.querySelectorAll('[data-hpd-runtime-request]')).toHaveLength(1);

    thread.emit(snapshot([permissionRequest(), clientToolRequest()]));
    flushSync();
    expect(target.querySelectorAll('[data-hpd-runtime-request]')).toHaveLength(2);

    await unmount(component);
    target.remove();
  });
});
