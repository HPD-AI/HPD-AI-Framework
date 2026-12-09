/**
 * Keeps each Mermaid diagram at its own size under a Content Security Policy that blocks inline styles.
 *
 * Mermaid writes a diagram as `<svg width="100%" style="max-width: 204px">`. When the page's policy blocks inline
 * style attributes, only `width="100%"` applies, so a two-box flowchart stretches across the whole reply. Styles set
 * through the DOM are not blocked, so this copies the diagram's width onto `element.style`.
 */
export function keepMermaidSize(node: HTMLElement): { destroy(): void } {
  const apply = () => {
    for (const svg of node.querySelectorAll<SVGSVGElement>('.mermaid-diagram svg')) {
      if (svg.style.maxWidth) continue;
      const width = mermaidWidth(svg);
      if (width) svg.style.maxWidth = `${width}px`;
    }
  };
  apply();
  const observer = new MutationObserver(apply);
  observer.observe(node, { childList: true, subtree: true });
  return { destroy: () => observer.disconnect() };
}

/** The width Mermaid gave the diagram: its `max-width`, else its viewBox. */
export function mermaidWidth(svg: Element): number | null {
  const style = /max-width:\s*([\d.]+)px/.exec(svg.getAttribute('style') ?? '');
  if (style) return Number(style[1]);
  const viewBox = svg.getAttribute('viewBox')?.trim().split(/[\s,]+/);
  const width = viewBox?.length === 4 ? Number(viewBox[2]) : NaN;
  return Number.isFinite(width) && width > 0 ? width : null;
}
