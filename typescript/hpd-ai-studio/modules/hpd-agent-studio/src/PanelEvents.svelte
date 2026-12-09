<script lang="ts">
  import type { ThreadEventLogEntry, ThreadEventLogState } from "@hpd-research/hpd-agent-headless-ui-svelte";

  let { log }: { log: ThreadEventLogState | null } = $props();

  let selected = $state<number | null>(null);
  // Runs of the same type collapse into one row (a stream of text deltas reads as one line, ×n).
  const rows = $derived.by(() => {
    const result: { first: ThreadEventLogEntry; last: ThreadEventLogEntry; count: number }[] = [];
    for (const entry of log?.entries ?? []) {
      const run = result.at(-1);
      if (run && run.last.type === entry.type) { run.last = entry; run.count += 1; }
      else result.push({ first: entry, last: entry, count: 1 });
    }
    return result;
  });
  const detail = $derived(selected == null ? null : log?.entries.find(entry => entry.index === selected) ?? null);
  const clock = (value: string | null) => value ? new Date(value).toLocaleTimeString([], { hour12: false }) : "";
</script>

{#if !log || log.total === 0}
  <p class="px-4 py-3.5 text-body-sm text-studio-muted">No events yet.</p>
{:else}
  <!-- The log takes the panel's free height and scrolls in it; the event picked below it keeps its own scroll. -->
  <div class="flex h-full min-h-0 flex-col">
  <section class="flex min-h-32 flex-1 flex-col border-b border-studio-line py-2 last:border-b-0">
    <ol class="min-h-0 flex-1 overflow-y-auto px-2 font-mono text-[0.6875rem]" aria-label="Event log">
      {#each rows as row (row.first.index)}
        {@const open = selected != null && selected >= row.first.index && selected <= row.last.index}
        <li>
          <button type="button" class={["grid w-full grid-cols-[1fr_auto] gap-x-2 rounded-studio-xs px-2 py-0.5 text-left", open ? "bg-studio-panel-soft text-studio-ink" : "text-studio-ink-soft hover:bg-studio-panel-soft"]}
            aria-pressed={open} onclick={() => (selected = open ? null : row.last.index)}>
            <span class="truncate">{row.first.type}{#if row.count > 1}<span class="text-studio-muted"> ×{row.count}</span>{/if}{#if row.first.phase === "replay"}<span class="text-studio-muted"> · replay</span>{/if}</span>
            <span class="tabular-nums text-studio-muted">{clock(row.last.timestamp)}</span>
          </button>
        </li>
      {/each}
    </ol>
  </section>

  {#if detail}
    <section class="shrink-0 px-4 py-3.5">
      <h3 class="mb-2 flex items-center gap-2 text-body-sm font-semibold">
        <span class="truncate font-mono">{detail.type}</span>
        {#if detail.sequenceNumber != null}<span class="text-xs font-normal text-studio-muted">#{detail.sequenceNumber}</span>{/if}
        <button type="button" class="ml-auto text-xs font-normal text-studio-muted hover:text-studio-ink" onclick={() => (selected = null)}>Close</button>
      </h3>
      <pre class="max-h-64 overflow-auto rounded-studio-xs bg-studio-panel-soft p-2 font-mono text-[0.6875rem] leading-snug">{JSON.stringify(detail.event, null, 2)}</pre>
    </section>
  {/if}
  </div>
{/if}
