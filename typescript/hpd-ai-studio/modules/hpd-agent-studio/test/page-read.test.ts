import assert from "node:assert/strict";
import test from "node:test";
import { pageRead, pageReads } from "../src/page-read.ts";

const session = { resource: "token" };

test("a page without a record reads at once, whatever the shell observes", () => {
  assert.deepEqual(pageRead({}, null, { state: "loading" }), { kind: "read", key: "" });
  assert.deepEqual(pageRead({}, null, { state: "failed", code: "x" }), { kind: "read", key: "" });
});

test("a page about a record waits until the shell has resolved it", () => {
  assert.deepEqual(pageRead(session, null, { state: "unobserved" }), { kind: "waiting" });
  assert.deepEqual(pageRead(session, null, { state: "loading", previous: null }), { kind: "waiting" });
  assert.deepEqual(pageRead(session, { authorityChecksum: "a" }, { state: "value" }), { kind: "read", key: "a" });
});

test("a renewal of the same record keeps the key, another record changes it", () => {
  const before = pageRead(session, { authorityChecksum: "a" }, { state: "value" });
  assert.deepEqual(pageRead(session, { authorityChecksum: "a" }, { state: "loading" }), before);
  assert.notDeepEqual(pageRead(session, { authorityChecksum: "b" }, { state: "value" }), before);
});

test("a record the shell could not resolve is unavailable, not waited for", () => {
  for (const state of ["denied", "failed", "unavailable", "unsupported"])
    assert.deepEqual(pageRead(session, null, { state, code: "x" }), { kind: "unavailable" });
});

test("a new read, or leaving the page, ends the read before", () => {
  const reads = pageReads();
  const first = reads.start();
  assert.equal(first.aborted, false);
  const refresh = reads.start();
  assert.deepEqual([first.aborted, refresh.aborted], [true, false]);
  reads.stop();
  assert.equal(refresh.aborted, true);
  assert.equal(reads.start().aborted, false);
});
