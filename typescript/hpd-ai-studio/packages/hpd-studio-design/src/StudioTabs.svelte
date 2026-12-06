<script lang="ts" generics="T extends string">
  interface Props {
    label: string;
    /** Items with an href are links between pages; without one they switch views of one thing. */
    items: readonly { id: T; label: string; href?: string }[];
    value: T;
    onchange?: (value: T) => void;
  }

  let { label, items, value, onchange }: Props = $props();
  const links = $derived(items.some(item => item.href));
  const bar = 'flex gap-5 overflow-x-auto border-b border-studio-line';
  const tab = '-mb-px whitespace-nowrap border-b-2 pb-2.5 pt-1 text-body font-medium transition-colors studio-focus-ring';
  const tone = (selected: boolean) => selected ? 'border-studio-accent text-studio-ink' : 'border-transparent text-studio-muted hover:text-studio-ink';

  function keydown(event: KeyboardEvent, index: number): void {
    const step = event.key === 'ArrowRight' ? 1 : event.key === 'ArrowLeft' ? -1 : 0;
    if (step === 0) return;
    event.preventDefault();
    const next = items[(index + step + items.length) % items.length]!;
    onchange?.(next.id);
    queueMicrotask(() => (event.currentTarget as HTMLElement | null)?.parentElement
      ?.querySelector<HTMLElement>(`[data-tab="${next.id}"]`)?.focus());
  }
</script>

{#if links}
  <nav class={bar} aria-label={label}>
    {#each items as item (item.id)}
      <a class={[tab, tone(item.id === value)]} href={item.href} aria-current={item.id === value ? 'page' : undefined}>{item.label}</a>
    {/each}
  </nav>
{:else}
  <div class={bar} role="tablist" aria-label={label}>
    {#each items as item, index (item.id)}
      {@const selected = item.id === value}
      <button type="button" role="tab" data-tab={item.id} aria-selected={selected} tabindex={selected ? 0 : -1}
        class={[tab, tone(selected)]} onclick={() => onchange?.(item.id)} onkeydown={event => keydown(event, index)}>{item.label}</button>
    {/each}
  </div>
{/if}
