import assert from 'node:assert/strict';
import { test } from 'node:test';
import { WorkflowClient } from '../dist/index.js';

test('the workflow client calls the workflow routes', async () => {
  const calls = [];
  const client = new WorkflowClient({
    baseUrl: 'https://example.test/api',
    fetch: async (url, init) => {
      calls.push([init.method, url.pathname, init.body, init.headers.get('Idempotency-Key')]);
      if (url.pathname.endsWith('/missing')) return new Response('{}', { status: 404 });
      if (url.pathname.endsWith('/cancel')) return new Response(null, { status: 204 });
      return Response.json({ runId: 'r', sessionId: 's', rootThreadId: 't' });
    },
  });

  const run = await client.start('post a', { input: 'go', idempotencyKey: 'k' });
  await client.cancel('r');
  const missing = await client.get('missing');

  assert.equal(run.runId, 'r');
  assert.equal(missing, null);
  assert.deepEqual(calls[0], ['POST', '/api/workflows/post%20a/runs', '{"input":"go"}', 'k']);
  assert.deepEqual(calls[1].slice(0, 2), ['POST', '/api/workflow-runs/r/cancel']);
});
