<script lang="ts">
  import type { Snippet } from 'svelte';

  interface Props {
    label: string;
    children?: Snippet;
  }

  let { label, children }: Props = $props();
</script>

<!-- Rows separated by hairlines inside one quiet frame. Fill it with StudioListRow. -->
<ul class="grid divide-y divide-studio-line overflow-hidden rounded-studio border border-studio-line bg-studio-panel" aria-label={label}>
  {@render children?.()}
</ul>
