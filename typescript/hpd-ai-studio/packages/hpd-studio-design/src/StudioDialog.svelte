<script lang="ts">
  import type { Snippet } from 'svelte';

  /**
   * A modal dialog on the native <dialog> element: the browser traps focus, Escape closes it, and focus returns to
   * what opened it. Parts follow the dialog machine the headless layer will use later: title, description, body,
   * footer.
   */
  interface Props {
    open: boolean;
    title: string;
    description?: string;
    /** Called when the dialog asks to close: Escape, the backdrop or a Cancel button. */
    onclose: () => void;
    /** Keeps the dialog open while work is running. */
    busy?: boolean;
    size?: 'small' | 'default';
    children?: Snippet;
    footer?: Snippet;
  }

  let { open, title, description, onclose, busy = false, size = 'default', children, footer }: Props = $props();
  let dialog = $state<HTMLDialogElement | null>(null);
  const titleId = `dialog-title-${Math.random().toString(36).slice(2)}`;

  $effect(() => {
    if (!dialog) return;
    if (open && !dialog.open) dialog.showModal();
    else if (!open && dialog.open) dialog.close();
  });

  function cancel(event: Event): void {
    event.preventDefault();
    if (!busy) onclose();
  }

  function backdrop(event: MouseEvent): void {
    if (event.target === dialog && !busy) onclose();
  }
</script>

<dialog bind:this={dialog} aria-labelledby={titleId} oncancel={cancel} onclick={backdrop}
  class="m-auto w-[calc(100%-2rem)] {size === 'small' ? 'max-w-md' : 'max-w-lg'} rounded-studio border border-studio-line bg-studio-panel p-0 text-studio-ink backdrop:bg-studio-ink/40">
  {#if open}
    <div class="grid gap-4 p-5">
      <div class="grid gap-1">
        <h2 id={titleId} class="text-heading font-semibold">{title}</h2>
        {#if description}<p class="text-body-sm text-studio-muted">{description}</p>{/if}
      </div>
      {@render children?.()}
      {#if footer}<div class="flex flex-wrap justify-end gap-2">{@render footer()}</div>{/if}
    </div>
  {/if}
</dialog>
