<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    label: string;
    class?: string;
    children?: Snippet;
  }

  let { label, class: className = '', children }: Props = $props();
</script>

<!-- Tabular data in a quiet frame. Write plain thead and tbody rows: cells get their padding and rules here. -->
<!-- svelte-ignore a11y_no_noninteractive_tabindex: a scrolling region must be reachable by keyboard. -->
<div class={['overflow-auto rounded-studio border border-studio-line bg-studio-panel studio-focus-ring', className]}
  role="region" aria-label={label} tabindex="0">
  <table class="w-full border-collapse text-left text-body-sm [&_td]:px-4 [&_td]:py-2.5 [&_td]:align-top [&_th]:whitespace-nowrap [&_th]:px-4 [&_th]:py-2 [&_th]:text-meta [&_th]:font-medium [&_th]:text-studio-muted [&_thead]:sticky [&_thead]:top-0 [&_thead]:bg-studio-panel-soft [&_tr]:border-b [&_tr]:border-studio-line [&_tbody_tr:last-child]:border-b-0">
    {@render children?.()}
  </table>
</div>
