/**
 * Keeps KaTeX's layout under a Content Security Policy that blocks inline styles.
 *
 * KaTeX positions every fraction bar, root and sub- or superscript with inline `style` attributes (heights, vertical
 * offsets, widths). A policy without 'unsafe-inline' for styles drops all of them, so a fraction collapses onto one
 * line. Styles set through the DOM are not blocked, so this copies each attribute onto `element.style`. It adds no
 * styling of its own: only what KaTeX wrote.
 */
export function keepKatexLayout(node: HTMLElement): { destroy(): void } {
  const apply = () => {
    for (const element of node.querySelectorAll<HTMLElement>('.katex [style]')) restoreBlockedStyle(element);
  };
  apply();
  const observer = new MutationObserver(apply);
  observer.observe(node, { childList: true, subtree: true });
  return { destroy: () => observer.disconnect() };
}

/** Applies an element's style attribute through the DOM when the policy left it unapplied. */
export function restoreBlockedStyle(element: Pick<HTMLElement, 'getAttribute' | 'style'>): boolean {
  const written = element.getAttribute('style');
  if (!written || element.style.cssText) return false;
  element.style.cssText = written;
  return true;
}
