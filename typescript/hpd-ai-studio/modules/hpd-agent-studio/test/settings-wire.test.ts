import assert from 'node:assert/strict';
import test from 'node:test';
import { chatSettings } from '../src/model-settings.ts';
import { replacementUpdate } from '../src/definition.ts';

test('chat settings carry reasoning as the camelCase names the server reads', () => {
  assert.deepEqual(chatSettings({ reasoning: 'off', reasoningOutput: 'none' }), { reasoning: { effort: 'none', output: 'none' } });
  assert.deepEqual(chatSettings({ reasoning: 'xhigh', reasoningOutput: 'summary' }), { reasoning: { effort: 'extraHigh', output: 'summary' } });
  assert.deepEqual(chatSettings({ reasoning: 'medium' }), { reasoning: { effort: 'medium' } });
  assert.deepEqual(chatSettings({ reasoningOutput: 'full' }), { reasoning: { output: 'full' } });
  assert.deepEqual(chatSettings({ temperature: 0.2 }), { temperature: 0.2 });
});

test('a replacement update names voice and toolGraph, never the removed audio section', () => {
  const update = replacementUpdate(
    { name: 'a', voice: { enabled: true }, toolGraph: { maxSteps: 3 } },
    { name: 'a', streaming: { coalesceDeltas: true } },
  );
  assert.deepEqual(update.clear?.slice().sort(), ['toolGraph', 'voice']);
  assert.deepEqual(update.streaming, { coalesceDeltas: true });
  assert.equal('audio' in update, false);

  const kept = replacementUpdate({ name: 'a' }, { name: 'a', voice: { greeting: 'hi' }, toolGraph: { timeout: '00:01:00' } });
  assert.deepEqual(kept.voice, { greeting: 'hi' });
  assert.deepEqual(kept.toolGraph, { timeout: '00:01:00' });
});
