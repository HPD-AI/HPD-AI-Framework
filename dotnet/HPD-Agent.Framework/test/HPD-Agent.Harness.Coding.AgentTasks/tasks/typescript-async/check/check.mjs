import assert from "node:assert/strict";
import { Stock } from "./dist/stock.js";
import { canSend, sendAll } from "./dist/orders.js";
import { low, report, total } from "./dist/report.js";
import { unpack } from "./dist/unpack.js";

const stock = new Stock();
assert.deepEqual(await unpack(stock, "tea=5;cup=2;tea=1"), ["tea", "cup"]);
assert.equal(await stock.count("tea"), 6);
assert.equal(await stock.has("pot"), false);
assert.equal(await stock.has("cup"), true);
assert.equal(await canSend(stock, { id: "x", lines: [{ item: "cup", count: 3 }] }), false);
assert.deepEqual(await sendAll(stock, [
  { id: "a", lines: [{ item: "tea", count: 4 }] },
  { id: "b", lines: [{ item: "tea", count: 4 }] },
  { id: "c", lines: [{ item: "tea", count: 2 }, { item: "cup", count: 1 }] },
  { id: "d", lines: [{ item: "tea", count: 1 }] },
]), ["b", "d"]);
assert.equal(await stock.count("tea"), 0);
await assert.rejects(async () => stock.take("cup", 9), /only 1 of cup left/);
assert.equal(await stock.count("cup"), 1);
assert.deepEqual(await low(stock, 1), ["tea"]);
assert.equal(await total(stock), 1);
assert.equal(await report(stock), "2 items, 1 pieces, low: cup, tea");
