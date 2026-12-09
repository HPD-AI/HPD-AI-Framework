import { describe, expect, it } from 'vitest';
import { repairStreamingMarkdown } from '../src/markdown-text/index.js';
import { createMarkdownTextModel } from '../src/markdown-text/props.js';

describe('repairStreamingMarkdown', () => {
  it.each([
    ['closes bold', 'The disk is **full', 'The disk is **full**'],
    ['closes italic', 'It was *probably', 'It was *probably*'],
    ['closes strikethrough', 'Use ~~the old', 'Use ~~the old~~'],
    ['closes the most recent first', 'A **big *deal', 'A **big *deal***'],
    ['closes inline code and nothing inside it', 'Run `npm **i', 'Run `npm **i`'],
    ['drops an opener with nothing after it', 'The disk is **', 'The disk is '],
    ['shows an unfinished link as its text', 'See [the docs](https://exa', 'See the docs'],
    ['shows an unfinished link label as text', 'See [the do', 'See the do'],
    ['leaves out an image being written', 'Here ![chart](https://x', 'Here '],
    ['closes a code fence', '```ts\nconst a = 1', '```ts\nconst a = 1\n```'],
    ['closes a tilde fence with its own marker', '~~~~\ncode', '~~~~\ncode\n~~~~'],
  ])('%s', (_name, input, expected) => {
    expect(repairStreamingMarkdown(input)).toBe(expected);
  });

  it.each([
    ['finished markdown', 'Some **bold**, *italic* and `code`.'],
    ['a list with star bullets', '* first\n* second'],
    ['snake_case and dunder names', 'Call __init__ on my_var'],
    ['an escaped star', 'Costs 5 \\* 3'],
    ['a closed fence', '```\na **b\n```\n\nDone.'],
    ['an unfinished Mermaid diagram, which shows as code until it closes', 'Flow:\n\n```mermaid\ngraph TD\n  A -->'],
    ['an unfinished math block', '```math\nx^2 +'],
    ['a table still arriving', '| a | b |\n|---|---|\n| 1 |'],
  ])('leaves %s alone', (_name, input) => {
    expect(repairStreamingMarkdown(input)).toBe(input);
  });

  it('repairs only the last block', () => {
    expect(repairStreamingMarkdown('An *odd star in a finished paragraph.\n\nNow **bold'))
      .toBe('An *odd star in a finished paragraph.\n\nNow **bold**');
  });

  it('runs only while streaming, and can be turned off', () => {
    expect(createMarkdownTextModel({ text: 'a **b', streaming: true }).source).toBe('a **b**');
    expect(createMarkdownTextModel({ text: 'a **b', streaming: false }).source).toBe('a **b');
    expect(createMarkdownTextModel({ text: 'a **b', streaming: true, streamingRepair: false }).source).toBe('a **b');
  });
});
