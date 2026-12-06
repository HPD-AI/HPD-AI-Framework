<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    items: readonly { label: string; value: string | number }[];
    /** A first cell, such as a trend line, before the numbers. */
    lead?: Snippet;
  }

  let { items, lead }: Props = $props();
</script>

<!-- A row of headline numbers. -->
<!-- Each cell draws its own top and left rule, offset under the frame, so a short last row leaves no colored gap. -->
<dl class="grid grid-cols-[repeat(auto-fit,minmax(8.5rem,1fr))] overflow-hidden rounded-studio border border-studio-line bg-studio-panel">
  {#if lead}<div class="-ml-px -mt-px grid gap-1 border-l border-t border-studio-line px-4 py-3">{@render lead()}</div>{/if}
  {#each items as item (item.label)}
    <div class="-ml-px -mt-px grid gap-1 border-l border-t border-studio-line px-4 py-3">
      <dt class="text-body-sm text-studio-muted">{item.label}</dt>
      <dd class="text-title font-semibold tabular-nums text-studio-ink">{item.value}</dd>
    </div>
  {/each}
</dl>
