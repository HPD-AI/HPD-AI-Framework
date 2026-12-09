<script lang="ts" generics="T extends string">
  /**
   * An actions menu behind a small trigger button. Arrow keys move between items, Enter or Space chooses, Escape
   * and clicking elsewhere close it and return focus to the trigger. Parts follow the menu machine the headless layer
   * will use later: trigger, content, item.
   */
  interface Item { id: T; label: string; danger?: boolean; disabled?: boolean }
  interface Props {
    /** Accessible name of the trigger, for example "More actions for Team billing key". */
    label: string;
    items: readonly Item[];
    onselect: (id: T) => void;
    disabled?: boolean;
  }

  let { label, items, onselect, disabled = false }: Props = $props();
  let open = $state(false);
  let root = $state<HTMLElement | null>(null);
  let trigger = $state<HTMLButtonElement | null>(null);

  function show(): void {
    open = true;
    queueMicrotask(() => focusItem(0));
  }

  function hide(returnFocus = true): void {
    open = false;
    if (returnFocus) trigger?.focus();
  }

  function enabled(): HTMLButtonElement[] {
    return [...(root?.querySelectorAll<HTMLButtonElement>('[role="menuitem"]:not([disabled])') ?? [])];
  }

  function focusItem(index: number): void {
    const list = enabled();
    if (list.length > 0) list[(index + list.length) % list.length]!.focus();
  }

  function keydown(event: KeyboardEvent): void {
    const list = enabled();
    const current = list.indexOf(document.activeElement as HTMLButtonElement);
    if (event.key === 'ArrowDown') { event.preventDefault(); focusItem(current + 1); }
    else if (event.key === 'ArrowUp') { event.preventDefault(); focusItem(current - 1); }
    else if (event.key === 'Home') { event.preventDefault(); focusItem(0); }
    else if (event.key === 'End') { event.preventDefault(); focusItem(list.length - 1); }
    else if (event.key === 'Escape') { event.preventDefault(); hide(); }
    else if (event.key === 'Tab') hide(false);
  }

  function choose(item: Item): void {
    hide();
    onselect(item.id);
  }

  $effect(() => {
    if (!open) return;
    const outside = (event: PointerEvent) => { if (root && !root.contains(event.target as Node)) hide(false); };
    document.addEventListener('pointerdown', outside, true);
    return () => document.removeEventListener('pointerdown', outside, true);
  });
</script>

<div class="relative inline-flex" bind:this={root}>
  <button bind:this={trigger} type="button" class="studio-button studio-button-sm studio-button-ghost px-2" aria-label={label}
    aria-haspopup="menu" aria-expanded={open} {disabled}
    onclick={() => (open ? hide() : show())}
    onkeydown={event => { if (event.key === 'ArrowDown' && !open) { event.preventDefault(); show(); } }}>
    <svg viewBox="0 0 16 16" class="size-4" fill="currentColor" aria-hidden="true"><circle cx="3" cy="8" r="1.4" /><circle cx="8" cy="8" r="1.4" /><circle cx="13" cy="8" r="1.4" /></svg>
  </button>
  {#if open}
    <div role="menu" tabindex="-1" aria-label={label} onkeydown={keydown}
      class="absolute right-0 top-full z-20 mt-1 grid min-w-44 gap-0.5 rounded-studio-sm border border-studio-line bg-studio-panel-raised p-1 shadow-lg">
      {#each items as item (item.id)}
        <button type="button" role="menuitem" tabindex="-1" disabled={item.disabled}
          class="rounded-studio-sm px-2.5 py-1.5 text-left text-body-sm outline-none hover:bg-studio-panel-soft focus:bg-studio-panel-soft disabled:text-studio-disabled {item.danger ? 'text-studio-danger' : 'text-studio-ink'}"
          onclick={() => choose(item)}>{item.label}</button>
      {/each}
    </div>
  {/if}
</div>
