<script lang="ts">
  interface Item {
    label: string;
    value: string | number;
    /** Render the value in mono: only for IDs, paths and code. */
    code?: boolean;
  }

  interface Props {
    items: readonly Item[];
  }

  let { items }: Props = $props();
</script>

<!-- Label and value side by side when there is room; stacked when the container is narrow. -->
<div class="@container">
  <dl class="grid gap-x-6 gap-y-2.5 text-body @md:grid-cols-[minmax(9rem,14rem)_minmax(0,1fr)]">
    {#each items as item (item.label)}
      <dt class="text-studio-muted">{item.label}</dt>
      <dd class={['-mt-2 text-studio-ink studio-text-safe @md:mt-0', item.code && 'font-mono text-code']}>{item.value}</dd>
    {/each}
  </dl>
</div>
