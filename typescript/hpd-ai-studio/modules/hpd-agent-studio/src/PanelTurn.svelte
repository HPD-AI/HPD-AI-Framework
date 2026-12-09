<script lang="ts">
  import { getTurnUsage, usageTokens, type ThreadStateSnapshot } from "@hpd-research/hpd-agent-headless-ui-svelte";
  import { span } from "./span.ts";
  import { formatDuration, toolDuration, turnTimeline, turnTools } from "./turn-detail.ts";
  import { formatTokens } from "./usage-display.ts";

  let { projection }: { projection: ThreadStateSnapshot["projection"] } = $props();

  const heading = "mb-2 text-body-sm font-semibold";
  const turns = $derived(projection.workGroups.filter(group => group.turnId));
  // The latest turn unless one was picked; a new turn moves back to the latest.
  let picked = $state<string | null>(null);
  const index = $derived.by(() => {
    const at = picked ? turns.findIndex(group => group.id === picked) : -1;
    return at >= 0 ? at : turns.length - 1;
  });
  const group = $derived(turns[index] ?? null);
  // A working turn's clock ticks.
  let now = $state(Date.now());
  $effect(() => {
    if (group?.status !== "working") return;
    const timer = setInterval(() => { now = Date.now(); }, 500);
    return () => clearInterval(timer);
  });
  const timeline = $derived(group ? turnTimeline(group, group.status === "working" ? now : Date.now()) : null);
  const tools = $derived(group ? turnTools(group) : []);
  const usage = $derived(group ? getTurnUsage(projection, group.turnId) : null);
  const step = (by: number) => { picked = turns[Math.min(turns.length - 1, Math.max(0, index + by))]?.id ?? null; };
  const tone = (status: string) => status === "failed" || status === "error" ? "text-studio-danger" : status === "cancelled" ? "text-studio-muted" : status === "working" || status === "active" || status === "running" ? "text-studio-accent" : "text-studio-ink-soft";
</script>

{#if !group}
  <p class="px-4 py-3.5 text-body-sm text-studio-muted">No turns yet.</p>
{:else}
  <section class="border-b border-studio-line px-4 py-3.5">
    <div class="mb-2 flex items-center gap-2">
      <h3 class="text-body-sm font-semibold">Turn {index + 1} <span class="font-normal text-studio-muted">of {turns.length}</span></h3>
      <span class={["text-xs", tone(group.status)]}>{group.status}</span>
      <div class="ml-auto flex gap-1">
        <button type="button" class="studio-button studio-button-sm px-2" aria-label="Previous turn" disabled={index === 0} onclick={() => step(-1)}>‹</button>
        <button type="button" class="studio-button studio-button-sm px-2" aria-label="Next turn" disabled={index === turns.length - 1} onclick={() => step(1)}>›</button>
      </div>
    </div>
    {#if timeline}
      <p class="mb-1.5 text-xs tabular-nums text-studio-ink-soft">{formatDuration(timeline.duration)}{group.status === "working" ? " so far" : ""}</p>
      <div class="relative h-3 overflow-hidden rounded-studio-xs bg-studio-panel-soft">
        {#each timeline.segments as segment, i (i)}
          <i class={["absolute inset-y-0", segment.kind === "tool" ? "bg-studio-warning" : "bg-studio-accent/50"]}
            title={`${segment.kind === "tool" ? segment.tools.join(", ") : "Model (inferred)"} · ${formatDuration(segment.end - segment.start)}`}
            use:span={{ start: segment.start / Math.max(1, timeline.duration), size: (segment.end - segment.start) / Math.max(1, timeline.duration) }}></i>
        {/each}
      </div>
      <p class="mt-1.5 flex gap-3 text-xs text-studio-muted"><span><i class="mr-1 inline-block size-2 rounded-full bg-studio-accent/50"></i>model, inferred</span><span><i class="mr-1 inline-block size-2 rounded-full bg-studio-warning"></i>tools</span></p>
    {/if}
    {#if group.error}<p class="mt-2 text-xs text-studio-danger">{group.error}</p>{/if}
  </section>

  <section class="border-b border-studio-line px-4 py-3.5">
    <h3 class={heading}>Tools <span class="font-normal text-studio-muted">{tools.length || ""}</span></h3>
    {#if tools.length === 0}
      <p class="text-body-sm text-studio-muted">None called</p>
    {:else}
      <ol class="grid max-h-56 gap-1 overflow-y-auto pr-1">
        {#each tools as tool (tool.callId)}
          <li class="grid grid-cols-[1fr_auto] gap-x-2 text-xs" title={tool.error ?? undefined}>
            <span class="truncate font-mono">{tool.name}</span>
            <span class={["tabular-nums", tone(tool.status)]}>{tool.endTime ? formatDuration(toolDuration(tool, now)) : tool.status}</span>
          </li>
        {/each}
      </ol>
    {/if}
  </section>

  <section class="px-4 py-3.5">
    <h3 class={heading}>Model</h3>
    {#if usage}
      <ol class="grid gap-1">
        {#each usage.models as model (`${model.providerKey}:${model.modelId}`)}
          <li class="grid grid-cols-[1fr_auto] gap-x-2 text-xs tabular-nums">
            <span class="truncate font-mono">{model.modelId ?? "unknown model"}</span>
            <span class="text-studio-ink-soft">{model.calls} {model.calls === 1 ? "call" : "calls"}</span>
            <span class="col-span-2 text-studio-muted">{formatTokens(model.usage.inputTokenCount ?? 0)} in · {formatTokens(model.usage.outputTokenCount ?? 0)} out{#if model.usage.reasoningTokenCount} · {formatTokens(model.usage.reasoningTokenCount)} reasoning{/if} · {formatTokens(usageTokens(model.usage))} total</span>
          </li>
        {/each}
      </ol>
    {:else}
      <p class="text-body-sm text-studio-muted">{group.status === "working" ? "Shows when the turn ends" : "Not reported"}</p>
    {/if}
  </section>
{/if}
