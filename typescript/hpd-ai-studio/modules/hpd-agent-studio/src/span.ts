/**
 * Places a bar's fill or segment by fraction of its track. Studio's CSP blocks style attributes, so the position is
 * written through the CSSOM, which it allows.
 */
export function span(node: HTMLElement, value: { start?: number; size: number }) {
  const apply = (next: { start?: number; size: number }) => {
    node.style.left = `${fraction(next.start ?? 0) * 100}%`;
    node.style.width = `${fraction(next.size) * 100}%`;
  };
  apply(value);
  return { update: apply };
}

function fraction(value: number): number {
  return Number.isFinite(value) ? Math.min(1, Math.max(0, value)) : 0;
}
