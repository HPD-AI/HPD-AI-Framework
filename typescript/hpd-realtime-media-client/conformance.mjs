// Generated: runs the shared signaling fixtures against this client's built output. Every
// client language has a runner like this over the same fixture file.
import assert from 'node:assert/strict';
import fs from 'node:fs';
import { errorFromResponse, hangUp, sendOffer, sendCandidates } from './dist/index.js';

const operations = { SendOffer: sendOffer, SendCandidates: sendCandidates, HangUp: hangUp };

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
      return new Response(fixture.responseStatus === 204 ? null : fixture.responseBody, { status: fixture.responseStatus, headers: { 'content-type': fixture.responseContentType ?? 'application/json' } });
    };
    const send = operations[fixture.operation];
    assert.ok(send, `${fixture.name}: unknown operation '${fixture.operation}'`);
    let result;
    let error;
    try {
      result = await send({ endpoint: fixture.endpoint, fetch }, fixture.input);
    } catch (caught) {
      error = caught;
    }
    assert.deepEqual(sent, { url: fixture.endpoint, method: fixture.expectedMethod, body: fixture.expectedBody }, fixture.name);
    if (fixture.expectedReason) {
      assert.ok(error, `${fixture.name}: expected a refusal`);
      assert.equal(error.reason, fixture.expectedReason, fixture.name);
      assert.equal(error.status, fixture.responseStatus, fixture.name);
    } else {
      if (error) throw error;
      assert.deepEqual(result ?? null, fixture.expectedResult ?? null, fixture.name);
    }
  } else {
    throw new Error(`Unknown fixture kind '${fixture.kind}'.`);
  }
  count++;
}
console.log(`conformance: ${count} fixtures passed`);
