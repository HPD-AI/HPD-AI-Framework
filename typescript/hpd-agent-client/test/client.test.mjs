import assert from 'node:assert/strict';
import { test } from 'node:test';
import {
  AgentClient,
  ClientToolRegistry,
  HpdApiError,
  ThreadHistoryProjection,
  createExpandedToolHarness,
  model,
} from '../dist/index.js';

const origin = { sessionId: 's', threadId: 'main' };
const child = { sessionId: 's', threadId: 'child' };

function delta(text, id, route = origin) {
  const event = { version: '1.0', type: 'TEXT_DELTA', text, messageId: 'm' };
  if (id) event.threadSequenceNumber = Number(id);
  return (id ? `id: ${id}\n` : '') + 'event: live-agent-event\n'
    + `data: ${JSON.stringify({ event, route: { origin: route, path: route === origin ? [origin] : [origin, route] } })}\n\n`;
}

test('session input and observation resume from the last applied anchor event', async () => {
  const urls = [];
  const seen = [];
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url, init) => {
      urls.push(url);
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      if (url.pathname.endsWith('/state')) return Response.json({ observedCursor: { sequenceNumber: 9 } });
      if (url.pathname.endsWith('/inputs')) {
        // The route names the thread; the input names the agent that runs it.
        assert.equal(url.pathname, '/sessions/s/threads/main/inputs');
        const input = JSON.parse(init.body);
        assert.equal(input.version, '1.0');
        assert.equal(input.agentId, 'assistant');
        assert.deepEqual(input.messages[0].contents, [{ $type: 'text', text: 'Hello' }]);
        return Response.json({ admission: { type: 'started', threadExecutionId: 'e', startedAt: 'now' } });
      }
      if (url.pathname.endsWith('/executions/e')) return Response.json({ status: 'succeeded', finishedAt: 'now' });
      const after = url.searchParams.get('after');
      if (after === '0') return new Response(delta('one', '1') + delta('child', undefined, child));
      if (after === '1') return new Response(delta('duplicate', '1') + delta('two', '2'));
      assert.fail(`Unexpected request ${url}`);
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const controller = new AbortController();
  const observation = await thread.observe({
    hierarchy: 'threadAndDescendants',
    signal: controller.signal,
    handlers: {
      TEXT_DELTA: async ({ event, route }) => {
        await Promise.resolve();
        seen.push([event.text, route.origin.threadId]);
        if (event.text === 'two') controller.abort();
      },
    },
  });
  const result = await thread.send('Hello');
  assert.equal(result.admission.type, 'started');
  assert.equal((await result.execution.wait()).status, 'succeeded');
  await observation.done;
  assert.deepEqual(observation.appliedCursor, { value: '2' });
  assert.deepEqual(seen, [['one', 'main'], ['child', 'child'], ['two', 'main']]);
  assert.deepEqual(urls.filter(url => url.pathname.endsWith('/events')).map(url => url.searchParams.get('after')), ['0', '1']);
});

function token(...positions) {
  return Buffer.from(JSON.stringify(positions
    .map(([thread, sequence]) => ['s', thread, sequence])
    .sort((a, b) => (a[1] < b[1] ? -1 : a[1] > b[1] ? 1 : 0)))).toString('base64url');
}

function committed(text, id, sequence, route = origin) {
  const event = { version: '1.0', type: 'TEXT_DELTA', text, messageId: 'm', threadSequenceNumber: sequence };
  return `id: ${id}\nevent: agent-event\n`
    + `data: ${JSON.stringify({ event, route: { origin: route, path: route === origin ? [origin] : [origin, route] } })}\n\n`;
}

test('descendant events are deduped per thread and observation resumes from the cursor token', async () => {
  const afters = [];
  const seen = [];
  const controller = new AbortController();
  const firstChild = token(['main', 1], ['child', 1]);
  const last = token(['main', 2], ['child', 2]);
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => {
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      const after = url.searchParams.get('after');
      afters.push(after);
      assert.equal(url.searchParams.get('hierarchy'), 'threadAndDescendants');
      if (after === '0') return new Response(committed('one', '1', 1) + committed('c1', firstChild, 1, child));
      if (after === firstChild) {
        return new Response(committed('c1 again', firstChild, 1, child)
          + committed('c2', token(['main', 1], ['child', 2]), 2, child)
          + committed('two', last, 2));
      }
      assert.fail(`Unexpected request ${url}`);
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const observation = await thread.observe({
    hierarchy: 'threadAndDescendants',
    signal: controller.signal,
    handlers: {
      TEXT_DELTA: ({ event, route, cursor }) => {
        seen.push([event.text, route.origin.threadId, cursor.value]);
        if (event.text === 'two') controller.abort();
      },
    },
  });
  await observation.done;
  assert.deepEqual(seen, [
    ['one', 'main', '1'],
    ['c1', 'child', firstChild],
    ['c2', 'child', token(['main', 1], ['child', 2])],
    ['two', 'main', last],
  ]);
  assert.deepEqual(observation.appliedCursor, { value: last });
  assert.deepEqual(afters, ['0', firstChild]);
});

test('creating a session returns a handle on the first thread the server names', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => url.pathname === '/sessions'
      ? Response.json({ id: 's', firstThreadId: '3f9c2a' })
      : assert.fail(`Unexpected request ${url}`),
  });
  const { session, thread } = await client.sessions.create({}, { agentId: 'assistant' });
  assert.equal(session.id, 's');
  assert.equal(thread.sessionId, 's');
  assert.equal(thread.id, '3f9c2a');
});

test('creating a session refuses a response without a first thread', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async () => Response.json({ id: 's' }),
  });
  await assert.rejects(client.sessions.create(), /without a first thread/);
});

test('a cursor token that does not name the event thread stops observation', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => url.pathname === '/sessions'
      ? Response.json({ id: 's', firstThreadId: 'main' })
      : new Response(committed('c1', token(['main', 3]), 1, child)),
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  await assert.rejects(
    thread.observe({ hierarchy: 'threadAndDescendants' }).then(observation => observation.done),
    /did not match/);
});

test('a failed handler leaves the event unapplied and stops observation', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => url.pathname === '/sessions'
      ? Response.json({ id: 's', firstThreadId: 'main' })
      : new Response(delta('one', '1')),
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const observation = await thread.observe({
    after: { value: '0' },
    onEvent: () => { throw new Error('projection failed'); },
  });
  await assert.rejects(observation.done, /projection failed/);
  assert.deepEqual(observation.appliedCursor, { value: '0' });
});

test('a message sent while the thread runs joins the running turn', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => url.pathname === '/sessions'
      ? Response.json({ id: 's', firstThreadId: 'main' })
      : Response.json({ admission: { type: 'joined', threadExecutionId: 'running' } }, { status: 202 }),
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const result = await thread.send('also check the refund');
  assert.equal(result.admission.type, 'joined');
  assert.equal(result.execution.id, 'running');
});

test('unknown events are delivered with their route', async () => {
  const seen = [];
  const controller = new AbortController();
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => {
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      assert.equal(url.searchParams.get('after'), '8');
      return new Response('event: agent-event\nid: 9\ndata: ' + JSON.stringify({
        event: { version: '1.0', type: 'APP_EVENT', threadSequenceNumber: 9, value: 'custom' },
        route: { origin, path: [origin] },
      }) + '\n\n');
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const observation = await thread.observe({
    after: { value: '8' },
    signal: controller.signal,
    onUnknownEvent: ({ event, route }) => {
      seen.push([event.value, route.origin]);
      controller.abort();
    },
  });
  await observation.done;
  assert.deepEqual(seen, [['custom', origin]]);
  assert.deepEqual(observation.appliedCursor, { value: '9' });
});

test('a family handler and an event handler both receive a member', async () => {
  const seen = [];
  const controller = new AbortController();
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => {
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      return new Response('event: agent-event\nid: 9\ndata: ' + JSON.stringify({
        event: { version: '1.0', type: 'TEXT_DELTA', threadSequenceNumber: 9, text: 'hi', messageId: 'm' },
        route: { origin, path: [origin] },
      }) + '\n\n');
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const observation = await thread.observe({
    after: { value: '8' },
    signal: controller.signal,
    handlers: { TEXT_DELTA: () => { seen.push('event'); } },
    families: {
      text: ({ event }) => { seen.push(`family:${event.type}`); },
      tool: () => { seen.push('wrong family'); },
    },
    onEvent: () => { controller.abort(); },
  });
  await observation.done;
  assert.deepEqual(seen, ['event', 'family:TEXT_DELTA']);
});

test('multipart upload delegates boundary creation to fetch and uses the file field', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    headers: { 'Content-Type': 'application/json' },
    fetch: async (url, init) => {
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      assert.equal(url.pathname, '/sessions/s/threads/main/content');
      assert.equal(init.headers.has('Content-Type'), false);
      const file = init.body.get('file');
      assert.equal(file.name, 'hello.txt');
      assert.equal(await file.text(), 'Hello');
      return Response.json({ id: 'uploaded' }, { status: 201 });
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  assert.equal((await thread.content.upload(new Blob(['Hello']), 'hello.txt')).id, 'uploaded');
});

test('client tool harnesses register local handlers and expose model schemas', async () => {
  const harness = createExpandedToolHarness('ui', 'Connected UI tools', [{
    name: 'show_toast',
    description: 'Shows a toast.',
    parametersSchema: {
      type: 'object',
      properties: { message: { type: 'string' } },
      required: ['message'],
    },
  }]);
  const registry = new ClientToolRegistry()
    .registerHarness(harness, ({ arguments: input }) => `Toast: ${String(input.message)}`);

  assert.deepEqual(registry.clientToolHarnesses, [harness]);
  const result = await registry.invoke({
    requestId: 'request-1',
    toolName: 'ui.show_toast',
    callId: 'call-1',
    arguments: { message: 'Ready' },
  });
  assert.deepEqual(result, {
    outcome: 'Completed',
    content: [{ type: 'text', text: 'Toast: Ready' }],
  });
});

test('history projects committed messages through the observed journal head', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => {
      if (url.pathname === '/sessions') return Response.json({ id: 's', firstThreadId: 'main' });
      if (url.pathname.endsWith('/state')) {
        return Response.json({ observedCursor: { sequenceNumber: 3 } });
      }
      if (url.pathname.endsWith('/events')) {
        const deliveries = [
          ['1', { version: '1.0', type: 'USER_MESSAGE', messageId: 'u', text: 'Hello', threadSequenceNumber: 1 }],
          ['2', {
            version: '1.0',
            type: 'TEXT_MESSAGE_START',
            messageId: 'a',
            role: 'assistant',
            source: 2,
            visibility: 0,
            threadSequenceNumber: 2,
          }],
          ['3', { version: '1.0', type: 'TEXT_DELTA', messageId: 'a', text: 'Hi', threadSequenceNumber: 3 }],
        ];
        return new Response(deliveries.map(([id, event]) => `id: ${id}\nevent: agent-event\n`
          + `data: ${JSON.stringify({ event, route: { origin, path: [origin] } })}\n\n`).join(''));
      }
      throw new Error(`Unexpected request ${url}`);
    },
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });

  const history = await thread.history();

  assert.deepEqual(history.appliedCursor, { value: '3' });
  assert.equal(history.messages.length, 2);
  assert.deepEqual(
    history.messages.map(message => [message.role, message.text, message.source]),
    [['user', 'Hello', 'UserInput'], ['assistant', 'Hi', 'AssistantOutput']]);
});

test('client-wide and per-request signals and headers reach JSON requests', async () => {
  const clientAbort = new AbortController();
  let calls = 0;
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    abortSignal: clientAbort.signal,
    fetch: async (_url, init) => {
      calls += 1;
      assert.equal(new Headers(init.headers).get('x-request-test'), 'present');
      return await new Promise((_resolve, reject) => {
        init.signal.addEventListener('abort', () => reject(init.signal.reason), { once: true });
      });
    },
  });

  const call = client.sessions.get('s', {
    headers: { 'x-request-test': 'present' },
    timeoutMs: 5,
  });
  await assert.rejects(call, error => error instanceof Error && error.name === 'AbortError');
  assert.equal(calls, 1);
});

test('resource facades preserve agent, thread, content, execution, and evaluation scope', async () => {
  const paths = [];
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => {
      paths.push(url.pathname);
      if (url.pathname === '/sessions/s') return Response.json({ id: 's' });
      if (url.pathname === '/sessions/s/threads/main') {
        return Response.json({
          id: 'main',
          sessionId: 's',
          name: 'main',
          description: null,
          forkedFrom: null,
          forkedAtMessageId: null,
          forkedAtMessageIndex: null,
          createdAt: 'now',
          lastActivity: 'now',
          messageCount: 0,
          tags: null,
          ancestors: null,
          totalForks: 0,
        });
      }
      if (url.pathname === '/agents/a') {
        return Response.json({
          id: 'a', source: 'Stored', config: { name: 'Agent' }, processLocal: [],
          createdAt: 'now', updatedAt: 'now', isDefault: true, isEditable: true,
        });
      }
      if (url.pathname.endsWith('/thread-graph')) return Response.json({ threads: [] });
      if (url.pathname.endsWith('/content')) return Response.json([]);
      if (url.pathname.endsWith('/executions')) return Response.json([]);
      if (url.pathname.endsWith('/context-usage')) return Response.json({ inputTokenCount: 1 });
      if (url.pathname === '/evals/evaluators/catalog') return Response.json([]);
      if (url.pathname === '/evals/analytics/agent-comparison') {
        assert.equal(url.searchParams.get('agentIds'), 'support,sales');
        return Response.json({});
      }
      if (url.pathname === '/agents') {
        return Response.json([
          { id: 'helper', source: 'Code', config: { name: 'Helper' }, processLocal: [], owner: 'runtime', isDefault: false, isEditable: false },
          { id: 'a', source: 'Stored', config: { name: 'Agent' }, processLocal: [], isDefault: true, isEditable: true },
        ]);
      }
      throw new Error(`Unexpected request ${url}`);
    },
  });

  const session = await client.sessions.get('s');
  const thread = await session.threads.get('main');
  assert.equal(thread.agentId, undefined);
  assert.equal((await client.agents.get('a')).id, 'a');
  assert.equal((await client.agents.list()).length, 2);
  await thread.graph();
  await thread.content.list();
  await thread.executions.list();
  await thread.contextUsage();
  await thread.withAgent('helper').executions.list();
  await client.evaluations.catalog();
  await client.evaluations.compareAgents('tool-was-called:find', ['support', 'sales']);

  assert.deepEqual(paths, [
    '/sessions/s',
    '/sessions/s/threads/main',
    '/agents/a',
    '/agents',
    '/sessions/s/thread-graph',
    '/sessions/s/threads/main/content',
    // Reading executions names no agent, whichever handle asks.
    '/sessions/s/threads/main/executions',
    // Context usage is a fact about the thread; it names no agent.
    '/sessions/s/threads/main/context-usage',
    '/sessions/s/threads/main/executions',
    '/evals/evaluators/catalog',
    '/evals/analytics/agent-comparison',
  ]);
});

test('thread reads and execution control name no agent', async () => {
  const requests = [];
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url, init) => {
      const { pathname } = new URL(url);
      requests.push(`${init?.method ?? 'GET'} ${pathname}`);
      if (pathname === '/sessions/s') return Response.json({ id: 's', createdAt: 'now', lastActivity: 'now' });
      if (pathname === '/sessions/s/threads/main') {
        return Response.json({ id: 'main', sessionId: 's', name: 'main', createdAt: 'now', lastActivity: 'now', messageCount: 0, totalForks: 0 });
      }
      if (pathname.endsWith('/state')) {
        return Response.json({ observedCursor: { sequenceNumber: 0 }, activeExecution: null, pendingRequests: [] });
      }
      if (pathname.endsWith('/executions')) return Response.json([]);
      if (pathname.endsWith('/executions/e1')) {
        return Response.json({ threadExecutionId: 'e1', agentId: 'billing', sessionId: 's', threadId: 'main', status: 'active', startedAt: 'now', operations: [] });
      }
      if (pathname.endsWith('/responses')) return Response.json({ accepted: true });
      if (pathname.endsWith('/cancel')) return Response.json({ threadExecutionId: 'e1', status: 'cancelled', cancellationApplied: true });
      throw new Error(`Unexpected request ${init?.method ?? 'GET'} ${pathname}`);
    },
  });
  const thread = await (await client.sessions.get('s')).threads.get('main');
  requests.length = 0;

  await thread.state();
  await thread.executions.list();
  await thread.respond({ type: 'PERMISSION_RESPONSE', requestId: 'r1', sourceName: 'permission', choiceId: 'allow_once' });
  const execution = await thread.executions.get('e1');
  await execution.cancel();

  assert.deepEqual(requests, [
    'GET /sessions/s/threads/main/state',
    'GET /sessions/s/threads/main/executions',
    'POST /sessions/s/threads/main/responses',
    'POST /sessions/s/threads/main/executions/e1/cancel',
  ]);
});

test('agent capabilities read the harness-grouped capability route', async () => {
  let requested;
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url) => {
      requested = new URL(url).pathname;
      return Response.json({
        agentId: 'support/agent',
        epoch: 3,
        harnesses: [{
          id: 'Orders',
          name: 'Orders',
          description: '',
          collapsed: false,
          functions: [{
            id: 'refund_order',
            name: 'refund_order',
            description: 'Refund an order.',
            kind: 'Function',
            requiresPermission: true,
            collapsed: false,
            revealedBy: [],
            inputSchema: { type: 'object' },
            actions: [],
          }],
          subAgents: [],
          mcpServers: [],
          skills: [],
        }],
        standalone: { functions: [], subAgents: [] },
      });
    },
  });

  const capabilities = await client.agents.capabilities('support/agent');

  assert.equal(requested, '/agents/support%2Fagent/capabilities');
  assert.equal(capabilities.harnesses[0].functions[0].requiresPermission, true);
  assert.deepEqual(capabilities.standalone, { functions: [], subAgents: [] });
});

test('agent executions query runs by agent with an optional session and limit', async () => {
  let requested;
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url) => {
      requested = new URL(url);
      return Response.json([{
        threadExecutionId: 'run-1', agentId: 'writer', sessionId: 's-1', threadId: 'main',
        status: 'Succeeded', startedAt: '2026-01-01T00:00:00Z', finishedAt: null, error: null, operations: [],
        models: [{ providerKey: 'openai', modelId: 'gpt-a' }],
      }]);
    },
  });

  const executions = await client.agents.executions('writer', { sessionId: 's-1', limit: 5 });

  assert.equal(requested.pathname, '/executions');
  assert.equal(requested.searchParams.get('agentId'), 'writer');
  assert.equal(requested.searchParams.get('sessionId'), 's-1');
  assert.equal(requested.searchParams.get('limit'), '5');
  assert.equal(executions[0].threadExecutionId, 'run-1');
  assert.deepEqual(executions[0].models, [{ providerKey: 'openai', modelId: 'gpt-a' }]);
});

test('agents list and read definitions with their source, config, and process-local parts', async () => {
  const paths = [];
  const codeAgent = {
    id: 'reviewer',
    source: 'Code',
    config: { name: 'Reviewer' },
    processLocal: [{
      path: 'clients.Chat.override',
      kind: 'client',
      description: 'FakeChatClient for openai',
      details: { type: 'FakeChatClient', provider: 'openai' },
    }],
    owner: 'runtime',
    isDefault: true,
    isEditable: false,
  };
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url) => {
      const parsed = new URL(url);
      paths.push(parsed.pathname);
      return Response.json(parsed.pathname === '/agents' ? [codeAgent] : codeAgent);
    },
  });

  const listed = await client.agents.list();
  const read = await client.agents.get('reviewer');

  assert.deepEqual(paths, ['/agents', '/agents/reviewer']);
  assert.equal(listed[0].source, 'Code');
  assert.equal(listed[0].isEditable, false);
  assert.equal(read.config.name, 'Reviewer');
  assert.equal(read.processLocal[0].path, 'clients.Chat.override');
  assert.equal(read.processLocal[0].details.provider, 'openai');
});

test('agent writes surface definition codes and the read-only conflict', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url, init) => {
      const parsed = new URL(url);
      if (init.method === 'POST') {
        return Response.json({
          type: 'https://tools.ietf.org/html/rfc9110#section-15.5.1',
          title: 'One or more validation errors occurred.',
          status: 400,
          errors: {
            agent_harness_unknown: ["agent_harness_unknown: 'toolHarnesses[0].name' names harness 'Nope', which is not the exact activation identity of a harness of the runtime's composition."],
          },
        }, { status: 400 });
      }
      assert.equal(parsed.pathname, '/agents/reviewer');
      return Response.json({
        title: "The agent definition conflicts with the runtime's agents.",
        detail: "Agent definition 'reviewer' is declared in code by 'runtime' and cannot be deleted.",
        status: 409,
        code: 'agent_definition_read_only',
      }, { status: 409 });
    },
  });

  const refused = await client.agents.create({ agentId: 'stored', config: { toolHarnesses: ['Nope'] } })
    .then(() => assert.fail('create should reject'), (error) => error);
  assert.ok(refused instanceof HpdApiError);
  assert.equal(refused.status, 400);
  assert.match(refused.problem.errors.agent_harness_unknown[0], /'toolHarnesses\[0\]\.name'/);

  const conflict = await client.agents.delete('reviewer')
    .then(() => assert.fail('delete should reject'), (error) => error);
  assert.ok(conflict instanceof HpdApiError);
  assert.equal(conflict.status, 409);
  assert.equal(conflict.code, 'agent_definition_read_only');
  assert.match(conflict.message, /declared in code/);
});

test('composition reads what the runtime can run agents with', async () => {
  const paths = [];
  const responses = {
    '/composition/providers': [{
      key: 'openai', displayName: 'OpenAI', aliases: [], families: ['Chat', 'Embeddings'],
      documentationUri: null, secretNames: ['openai:ApiKey'],
      models: [{
        id: 'gpt-a', displayName: 'GPT A', inputModalities: ['text'], outputModalities: ['text'],
        supportsReasoning: true, supportsToolCalls: true, supportsAttachments: false,
      }],
    }],
    '/composition/harnesses': [{
      identity: 'App:App.Tools:GitHarness', name: 'GitHarness', description: null,
      inheritedHarnessIdentities: [], configType: null,
      functions: [{ name: 'commit', description: 'Commits.', requiresApproval: true }],
    }],
    '/composition/middleware': [{
      identity: 'retry', name: 'RetryMiddleware', configType: null, keepsSessionState: false, keepsThreadState: true,
    }],
    '/composition/events': {
      digest: 'sha256:events',
      events: [{ discriminator: 'TEXT_DELTA', contractName: 'TextDeltaEvent', durability: 'LiveOnly', moduleId: 'core', contractDigest: 'sha256:x' }],
    },
    '/composition/inputs': {
      digest: 'sha256:inputs',
      inputs: [{ discriminator: 'USER_MESSAGE', contractName: 'UserMessageInput', moduleId: 'core', isPublic: true }],
    },
  };
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url) => {
      const { pathname } = new URL(url);
      paths.push(pathname);
      return Response.json(responses[pathname]);
    },
  });

  const providers = await client.composition.providers();
  const harnesses = await client.composition.harnesses();
  const middleware = await client.composition.middleware();
  const events = await client.composition.events();
  const inputs = await client.composition.inputs();

  assert.deepEqual(paths, Object.keys(responses));
  assert.deepEqual(providers[0].families, ['Chat', 'Embeddings']);
  assert.equal(providers[0].models[0].id, 'gpt-a');
  assert.equal(harnesses[0].functions[0].requiresApproval, true);
  assert.equal(middleware[0].keepsThreadState, true);
  assert.equal(events.digest, 'sha256:events');
  assert.equal(events.events[0].durability, 'LiveOnly');
  assert.equal(inputs.inputs[0].isPublic, true);
});

test('agent updates send the typed PATCH config and clearMetadata fields', async () => {
  let request;
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async (url, init) => {
      request = { url, init };
      return Response.json({
        id: 'a',
        source: 'Stored',
        config: { name: 'Patched Agent' },
        processLocal: [],
        createdAt: 'now',
        updatedAt: 'later',
        metadata: null,
        isDefault: false,
        isEditable: true,
      });
    },
  });

  await client.agents.update('a', {
    config: {
      name: 'Patched Agent',
      maxAgenticIterations: 20,
      toolHarnesses: [],
      clear: ['validation'],
    },
    clearMetadata: true,
  });

  assert.equal(request.url.pathname, '/agents/a');
  assert.equal(request.init.method, 'PATCH');
  assert.deepEqual(JSON.parse(request.init.body), {
    config: {
      name: 'Patched Agent',
      maxAgenticIterations: 20,
      toolHarnesses: [],
      clear: ['validation'],
    },
    clearMetadata: true,
  });
});

test('history projection preserves tool-call status, arguments, and result', () => {
  const projection = new ThreadHistoryProjection();
  projection.project({ type: 'TEXT_MESSAGE_START', messageId: 'a', role: 'assistant', source: 2 });
  projection.project({
    type: 'TOOL_CALL_START',
    messageId: 'a',
    callId: 'call-1',
    name: 'lookup',
    toolHarnessName: 'support',
  });
  projection.project({
    type: 'TOOL_CALL_ARGS',
    callId: 'call-1',
    argsJson: '{"ticket":"T-1"}',
  });
  projection.project({
    type: 'TOOL_CALL_RESULT',
    callId: 'call-1',
    name: 'lookup',
    result: { text: 'Open' },
  });

  assert.deepEqual(projection.snapshot()[0]?.toolCalls, [{
    callId: 'call-1',
    name: 'lookup',
    messageId: 'a',
    status: 'complete',
    arguments: { ticket: 'T-1' },
    result: { text: 'Open' },
    toolHarnessName: 'support',
  }]);
});

test('model authoring helper returns one generated chat configuration fragment', () => {
  assert.deepEqual(
    model(' openai ', ' gpt-5-mini ', { temperature: 0.2 }),
    {
      provider: { key: 'openai' },
      modelName: 'gpt-5-mini',
      temperature: 0.2,
    },
  );
  assert.throws(() => model(' ', 'gpt-5-mini'), /provider/);
  assert.throws(() => model('openai', ' '), /modelName/);
});

test('a message for a thread another agent is running is queued behind it', async () => {
  const client = new AgentClient({
    baseUrl: 'https://example.test',
    fetch: async url => url.pathname === '/sessions'
      ? Response.json({ id: 's', firstThreadId: 'main' })
      : Response.json({ admission: { type: 'queued', activeThreadExecutionId: 'other-agent-turn' } }, { status: 202 }),
  });
  const { thread } = await client.sessions.create({}, { agentId: 'assistant' });
  const result = await thread.send('check the refund');
  assert.equal(result.admission.type, 'queued');
  assert.equal(result.admission.activeThreadExecutionId, 'other-agent-turn');
  assert.equal(result.execution, undefined);
});

async function readSse(transport, query, lastEventId) {
  const messages = [];
  for await (const message of transport.streamSse('GET', '/events', query, lastEventId)) messages.push(message);
  return messages;
}

test('a stream that fell behind resumes after the carried cursor without from', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const requests = [];
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 1,
    fetch: async url => {
      requests.push(url.searchParams.toString());
      return requests.length === 1
        ? new Response('id: 1\nevent: agent-event\ndata: {"n":1}\n\nevent: fell-behind\ndata: {"cursor":"4"}\n\n')
        : new Response(requests.length === 2 ? 'id: 5\nevent: agent-event\ndata: {"n":5}\n\n' : '');
    },
  });
  const messages = await readSse(transport, new URLSearchParams({ from: 'live' }));
  assert.deepEqual(messages.map(message => message.id), ['1', '5']);
  assert.deepEqual(requests, ['from=live', 'after=4', 'after=5']);
});

test('CursorBeyondHead throws with its code and never reconnects', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  let requests = 0;
  const transport = new HpdTransport('https://example.test', {
    fetch: async () => {
      requests++;
      return new Response('event: error\ndata: {"code":"CursorBeyondHead","message":"past head"}\n\n');
    },
  });
  await assert.rejects(readSse(transport, new URLSearchParams({ after: '9' })),
    error => error.name === 'Error' && error.code === 'CursorBeyondHead' && error.message === 'past head');
  assert.equal(requests, 1);
});

test('StreamFailed retries within the budget and then throws', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  let requests = 0;
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 1,
    fetch: async () => {
      requests++;
      return new Response('event: error\ndata: {"code":"StreamFailed","message":"failed"}\n\n');
    },
  });
  await assert.rejects(readSse(transport, new URLSearchParams()), error => error.code === 'StreamFailed');
  assert.equal(requests, 2);
});

test('with resuming disabled terminal events are forwarded raw', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 0,
    fetch: async () => new Response('event: fell-behind\ndata: {"cursor":"4"}\n\n'),
  });
  const messages = await readSse(transport, new URLSearchParams());
  assert.deepEqual(messages, [{ event: 'fell-behind', data: { cursor: '4' } }]);
});

test('a stream that ends without a terminal event resumes after the last id seen', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const requests = [];
  const transport = new HpdTransport('https://example.test', {
    fetch: async (url, init) => {
      requests.push([url.searchParams.toString(), init.headers.get('Last-Event-ID')]);
      return requests.length === 1
        ? new Response('id: 1\nevent: agent-event\ndata: {"n":1}\n\n')
        : new Response(requests.length === 2 ? 'id: 2\nevent: agent-event\ndata: {"n":2}\n\n' : '');
    },
    sseMaxReconnects: 1,
  });
  const messages = await readSse(transport, new URLSearchParams({ from: 'live' }), '0');
  assert.deepEqual(messages.map(message => message.id), ['1', '2']);
  assert.deepEqual(requests, [['from=live', '0'], ['after=1', null], ['after=2', null]]);
});

test('a plain end before any id reconnects with the original query and ends once the budget is spent', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const requests = [];
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 2,
    fetch: async url => {
      requests.push(url.searchParams.toString());
      return new Response('');
    },
  });
  assert.deepEqual(await readSse(transport, new URLSearchParams({ from: 'live' })), []);
  assert.deepEqual(requests, ['from=live', 'from=live', 'from=live']);
});

test('with resuming disabled a plain end is not resumed', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  let requests = 0;
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 0,
    fetch: async () => {
      requests++;
      return new Response('id: 1\nevent: agent-event\ndata: {"n":1}\n\n');
    },
  });
  assert.equal((await readSse(transport, new URLSearchParams())).length, 1);
  assert.equal(requests, 1);
});

test('a stream that keeps delivering before it ends resumes past the budget and an empty end stops it', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const requests = [];
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 1,
    fetch: async url => {
      requests.push(url.searchParams.toString());
      const n = requests.length;
      return new Response(n <= 4 ? `id: ${n}\nevent: agent-event\ndata: {"n":${n}}\n\n` : '');
    },
  });
  const messages = await readSse(transport, new URLSearchParams());
  assert.deepEqual(messages.map(message => message.id), ['1', '2', '3', '4']);
  assert.deepEqual(requests, ['', 'after=1', 'after=2', 'after=3', 'after=4']);
});

test('fell-behind and StreamFailed after progress do not consume the budget', async () => {
  const { HpdTransport } = await import('../dist/runtime.js');
  const bodies = [
    'id: 1\nevent: agent-event\ndata: {"n":1}\n\nevent: fell-behind\ndata: {"cursor":"4"}\n\n',
    'id: 5\nevent: agent-event\ndata: {"n":5}\n\nevent: error\ndata: {"code":"StreamFailed","message":"failed"}\n\n',
    'id: 6\nevent: agent-event\ndata: {"n":6}\n\nevent: fell-behind\ndata: {"cursor":"8"}\n\n',
  ];
  let requests = 0;
  const transport = new HpdTransport('https://example.test', {
    sseMaxReconnects: 1,
    fetch: async () => new Response(bodies[requests++] ?? 'event: error\ndata: {"code":"StreamFailed","message":"failed"}\n\n'),
  });
  await assert.rejects(readSse(transport, new URLSearchParams()), error => error.code === 'StreamFailed');
  assert.equal(requests, 4);
});
