// Generated: runs the shared signaling fixtures against this client's built output. Every
// client language has a runner like this over the same fixture file.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { errorFromResponse, sendOffer, sendCandidates } from './dist/index.js';

const document = JSON.parse(fs.readFileSync(process.argv[2], 'utf8'));
let count = 0;
for (const fixture of document.fixtures) {
  if (fixture.kind === 'refusal') {
    const error = errorFromResponse(fixture.status, fixture.contentType, fixture.body);
    assert.equal(error.reason, fixture.expectedReason, fixture.name);
    assert.equal(error.status, fixture.status, fixture.name);
  } else if (fixture.kind === 'request') {
    let sent;
    const fetch = async (url, init) => {
      sent = { url, method: init.method, body: JSON.parse(init.body) };
      return new Response(fixture.responseStatus === 204 ? null : fixture.responseBody, { status: fixture.responseStatus, headers: { 'content-type': 'application/json' } });
    };
    const send = fixture.operation === 'SendOffer' ? sendOffer : sendCandidates;
    const result = await send({ endpoint: fixture.endpoint, fetch }, fixture.input);
    assert.deepEqual(sent, { url: fixture.endpoint, method: fixture.expectedMethod, body: fixture.expectedBody }, fixture.name);
    assert.deepEqual(result ?? null, fixture.expectedResult ?? null, fixture.name);
  } else {
    throw new Error(`Unknown fixture kind '${fixture.kind}'.`);
  }
  count++;
}
console.log(`conformance: ${count} fixtures passed`);
