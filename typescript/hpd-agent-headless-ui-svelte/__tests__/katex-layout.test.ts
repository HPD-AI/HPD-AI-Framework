import { describe, expect, it } from 'vitest';
import { restoreBlockedStyle } from '../src/markdown-text/katex-layout.js';
import { createMarkdownTextExtensions } from '../src/markdown-text/props.js';
import { Marked } from 'marked';

describe('restoreBlockedStyle', () => {
  it('applies a style the policy left unapplied', () => {
    const element = { getAttribute: () => 'height:1.2em;vertical-align:-0.3em;', style: { cssText: '' } };
    expect(restoreBlockedStyle(element as never)).toBe(true);
    expect(element.style.cssText).toBe('height:1.2em;vertical-align:-0.3em;');
  });

  it('leaves an applied style alone', () => {
    const element = { getAttribute: () => 'height:1em', style: { cssText: 'height: 1em;' } };
    expect(restoreBlockedStyle(element as never)).toBe(false);
  });
});

describe('katex: true', () => {
  it('reads inline single-dollar math, not prices', () => {
    const marked = new Marked(...createMarkdownTextExtensions({ katex: true }, false));
    const types = (source: string) => marked.lexer(source).flatMap((token) => ('tokens' in token ? token.tokens ?? [] : [])).map((token) => token.type);
    expect(types('The sum $\\sum_{i=1}^n i$ grows.')).toContain('inlineKatex');
    expect(types('It costs $5 and $10 today.')).not.toContain('inlineKatex');
  });
});
