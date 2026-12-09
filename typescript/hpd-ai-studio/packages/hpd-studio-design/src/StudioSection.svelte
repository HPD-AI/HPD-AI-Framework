<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    title: string;
    description?: string;
    actions?: Snippet;
    children?: Snippet;
  }

  let { title, description, actions, children }: Props = $props();
  const id = $props.id();
</script>

<!-- A titled region of a page. It sits on the page surface: no box around it. -->
<section class="grid gap-3" aria-labelledby={`${id}-title`}>
  <header class="flex flex-wrap items-end justify-between gap-x-4 gap-y-2">
    <div class="grid min-w-0 gap-0.5">
      <h2 id={`${id}-title`} class="text-heading font-semibold text-studio-ink">{title}</h2>
      {#if description}<p class="max-w-prose text-body-sm text-studio-muted studio-text-safe">{description}</p>{/if}
    </div>
    {#if actions}<div class="flex flex-wrap items-center gap-2">{@render actions()}</div>{/if}
  </header>
  {@render children?.()}
</section>
