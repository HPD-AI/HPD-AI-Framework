<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    /** A short label above the title, such as the parent section. Prefer `back` when it is a place to return to. */
    eyebrow?: string;
    /** A link back to the parent page. */
    back?: { href: string; label: string };
    title: string;
    description?: string;
    /** Badges or short facts shown beside the title. */
    meta?: Snippet;
    actions?: Snippet;
  }

  let { eyebrow, back, title, description, meta, actions }: Props = $props();
</script>

<header class="grid gap-1.5">
  {#if back}
    <a class="inline-flex w-fit items-center gap-1 rounded-studio-xs text-body-sm text-studio-muted hover:text-studio-ink studio-focus-ring" href={back.href}>
      <span aria-hidden="true">←</span>{back.label}
    </a>
  {:else if eyebrow}
    <p class="text-body-sm text-studio-muted">{eyebrow}</p>
  {/if}
  <div class="flex flex-wrap items-start justify-between gap-x-6 gap-y-3">
    <div class="grid min-w-0 flex-1 basis-80 gap-1">
      <div class="flex min-w-0 flex-wrap items-center gap-x-3 gap-y-1.5">
        <h1 class="text-title font-semibold tracking-tight text-studio-ink">{title}</h1>
        {#if meta}<div class="flex flex-wrap items-center gap-1.5">{@render meta()}</div>{/if}
      </div>
      {#if description}<p class="max-w-prose text-body text-studio-muted studio-text-safe">{description}</p>{/if}
    </div>
    {#if actions}<div class="flex shrink-0 flex-wrap items-center gap-2">{@render actions()}</div>{/if}
  </div>
</header>
