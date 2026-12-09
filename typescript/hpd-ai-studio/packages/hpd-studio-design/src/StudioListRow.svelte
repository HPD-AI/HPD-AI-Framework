<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    title: string;
    /** When set, the whole row is a link. */
    href?: string;
    description?: string;
    /** A small square on the left, such as an initial or a mark. */
    leading?: Snippet;
    /** Badges beside the title. */
    badges?: Snippet;
    /** Short facts under the description. Render each one as its own element. */
    meta?: Snippet;
    trailing?: Snippet;
    /** Buttons for the row, beside its link rather than inside it. */
    actions?: Snippet;
  }

  let { title, href, description, leading, badges, meta, trailing, actions }: Props = $props();
</script>

{#snippet body()}
  {#if leading}<div class="shrink-0">{@render leading()}</div>{/if}
  <div class="grid min-w-0 flex-1 gap-1">
    <div class="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
      <span class="text-body font-semibold text-studio-ink studio-text-safe">{title}</span>
      {#if badges}{@render badges()}{/if}
    </div>
    {#if description}<p class="line-clamp-2 text-body-sm text-studio-muted studio-text-safe">{description}</p>{/if}
    {#if meta}
      <div class="flex flex-wrap items-center gap-x-4 gap-y-1 text-meta text-studio-muted">{@render meta()}</div>
    {/if}
  </div>
  {#if trailing}<div class="shrink-0 self-center">{@render trailing()}</div>{/if}
{/snippet}

<li class={actions ? "flex items-center" : undefined}>
  {#if href}
    <a class="group flex min-w-0 flex-1 items-start gap-3 px-4 py-3.5 transition-colors hover:bg-studio-panel-soft focus-visible:bg-studio-panel-soft studio-focus-ring" {href}>
      {@render body()}
      <span class="shrink-0 self-center text-studio-muted transition-transform group-hover:translate-x-0.5" aria-hidden="true">›</span>
    </a>
  {:else}
    <div class="flex min-w-0 flex-1 items-start gap-3 px-4 py-3.5">{@render body()}</div>
  {/if}
  {#if actions}<div class="flex shrink-0 items-center gap-2 pr-4">{@render actions()}</div>{/if}
</li>
