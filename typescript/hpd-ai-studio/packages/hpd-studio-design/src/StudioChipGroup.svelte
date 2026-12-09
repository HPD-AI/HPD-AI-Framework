<script lang="ts" generics="T extends string">
  /**
   * A row of pill toggles: one value (single) or several (multiple). Arrow keys move between pills. When it does not
   * fit, the row scrolls sideways instead of wrapping, so it keeps one line. Parts follow the toggle-group machine the
   * headless layer will use later: root, item.
   */
  interface Item { id: T; label: string; count?: number }
  interface Props {
    label: string;
    items: readonly Item[];
    /** The chosen IDs; with multiple false, at most one. */
    value: readonly T[];
    onchange: (value: T[]) => void;
    multiple?: boolean;
  }

  let { label, items, value, onchange, multiple = false }: Props = $props();
  let root = $state<HTMLElement | null>(null);

  function toggle(id: T): void {
    if (multiple) onchange(value.includes(id) ? value.filter(item => item !== id) : [...value, id]);
    else onchange(value.includes(id) ? [] : [id]);
  }

  function keydown(event: KeyboardEvent): void {
    if (event.key !== 'ArrowRight' && event.key !== 'ArrowLeft') return;
    const pills = [...(root?.querySelectorAll<HTMLButtonElement>('button') ?? [])];
    const index = pills.indexOf(document.activeElement as HTMLButtonElement);
    if (index < 0) return;
    event.preventDefault();
    const next = pills[(index + (event.key === 'ArrowRight' ? 1 : -1) + pills.length) % pills.length];
    next?.focus();
    next?.scrollIntoView({ block: 'nearest', inline: 'nearest' });
  }
</script>

<div bind:this={root} role="group" aria-label={label} onkeydown={keydown}
  class="flex min-w-0 gap-1.5 overflow-x-auto pb-0.5 [scrollbar-width:thin]">
  {#each items as item (item.id)}
    {@const pressed = value.includes(item.id)}
    <button type="button" aria-pressed={pressed} onclick={() => toggle(item.id)}
      class="studio-focus-ring inline-flex shrink-0 items-center gap-1.5 rounded-studio-pill border px-2.5 py-1 text-meta font-medium {pressed ? 'border-studio-accent-line bg-studio-accent-soft text-studio-accent-ink' : 'border-studio-line bg-studio-panel text-studio-ink-soft hover:bg-studio-panel-soft'}">
      {item.label}
      {#if item.count !== undefined}<span class="text-studio-muted">{item.count}</span>{/if}
    </button>
  {/each}
</div>
