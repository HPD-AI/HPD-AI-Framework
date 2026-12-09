import { describe, expect, it } from 'vitest';
import { keepMermaidSize, mermaidWidth } from '../src/markdown-text/mermaid-size.js';

function svg(attributes: Record<string, string>): Element {
  const element = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  for (const [name, value] of Object.entries(attributes)) element.setAttribute(name, value);
  return element;
}

describe('mermaidWidth', () => {
  it('reads the max-width Mermaid wrote', () => {
    expect(mermaidWidth(svg({ style: 'max-width: 204.5px;', viewBox: '0 0 900 67' }))).toBe(204.5);
  });

  it('falls back to the viewBox width', () => {
    expect(mermaidWidth(svg({ viewBox: '0 0 320 67' }))).toBe(320);
  });

  it('gives nothing without either', () => {
    expect(mermaidWidth(svg({ width: '100%' }))).toBeNull();
  });
});

describe('keepMermaidSize', () => {
  it('sizes diagrams already there and ones added later', async () => {
    const root = document.createElement('div');
    root.innerHTML = '<div class="mermaid-diagram"><svg style="max-width: 120px"></svg></div>';
    const action = keepMermaidSize(root);
    expect(root.querySelector('svg')!.style.maxWidth).toBe('120px');

    root.insertAdjacentHTML('beforeend', '<div class="mermaid-diagram"><svg viewBox="0 0 300 50"></svg></div>');
    await Promise.resolve();
    expect(root.querySelectorAll('svg')[1]!.style.maxWidth).toBe('300px');
    action.destroy();
  });
});
