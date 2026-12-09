<script lang="ts">
  /** An agent's initial; an empty label gives the quiet mark for all agents. */
  let { label }: { label: string } = $props();
</script>

<span class={["grid size-5 shrink-0 place-items-center rounded-studio-xs text-meta font-semibold",
  label ? "bg-studio-accent-soft text-studio-accent-ink" : "border border-studio-line text-studio-muted"]} aria-hidden="true">
  {label ? label.charAt(0).toUpperCase() : "∗"}
</span>
