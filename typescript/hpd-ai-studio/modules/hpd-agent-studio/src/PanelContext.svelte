<script lang="ts">
  import { estimateUsageCost, type ThreadUsageState } from "@hpd-research/hpd-agent-headless-ui-svelte";
  import { span } from "./span.ts";
  import { catalogPrice, formatTokens, formatUsd, type UsageCatalogs } from "./usage-display.ts";

  let { usage, catalogs }: { usage: ThreadUsageState | null; catalogs: UsageCatalogs } = $props();

  const heading = "mb-2 text-body-sm font-semibold";
  const turns = $derived(usage ? usage.order.map(id => usage.turns[id]!).filter(Boolean) : []);
  const last = $derived(turns.at(-1) ?? null);
  // The last call's input is everything the model was sent, so it measures how full the window is.
  const window = $derived(last ? catalogs[last.lastCall.providerKey ?? ""]?.find(model => model.id === last.lastCall.modelId)?.contextWindow ?? null : null);
  const used = $derived(last?.lastCall.usage.inputTokenCount ?? 0);

  let running = $state(false);
  const rows = $derived.by(() => {
    let input = 0, output = 0;
    return turns.map((turn, index) => {
      input = running ? input + (turn.usage.inputTokenCount ?? 0) : turn.usage.inputTokenCount ?? 0;
      output = running ? output + (turn.usage.outputTokenCount ?? 0) : turn.usage.outputTokenCount ?? 0;
      return { id: turn.turnId, number: index + 1, input, output, failed: turn.outcome === "error" };
    });
  });
  const scale = $derived(Math.max(1, ...rows.map(row => row.input + row.output)));

  const total = $derived.by(() => {
    const sum: Record<"inputTokenCount" | "outputTokenCount" | "cachedInputTokenCount" | "reasoningTokenCount", number> =
      { inputTokenCount: 0, outputTokenCount: 0, cachedInputTokenCount: 0, reasoningTokenCount: 0 };
    for (const turn of turns) for (const key of Object.keys(sum) as (keyof typeof sum)[]) sum[key] += turn.usage[key] ?? 0;
    return sum;
  });
  const cost = $derived(estimateUsageCost(turns.flatMap(turn => turn.models), (provider, model) => catalogPrice(catalogs, provider, model)));
</script>

{#if turns.length === 0}
  <p class="px-4 py-3.5 text-body-sm text-studio-muted">No usage yet. It shows once a turn finishes.</p>
{:else}
  <section class="border-b border-studio-line px-4 py-3.5">
    <h3 class={heading}>Context window</h3>
    {#if window}
      <div class="relative h-2 overflow-hidden rounded-full bg-studio-panel-soft" role="meter" aria-label="Context used" aria-valuemin={0} aria-valuemax={window} aria-valuenow={used}>
        <i class={["absolute inset-y-0 rounded-full", used / window > 0.8 ? "bg-studio-warning" : "bg-studio-accent"]} use:span={{ size: used / window }}></i>
      </div>
      <p class="mt-1.5 text-xs tabular-nums text-studio-ink-soft">{formatTokens(used)} of {formatTokens(window)} · {Math.round(used / window * 100)}%</p>
    {:else}
      <p class="text-xs tabular-nums text-studio-ink-soft">{formatTokens(used)} tokens <span class="text-studio-muted">· the model's window isn't in its catalog</span></p>
    {/if}
    <p class="mt-1 text-xs text-studio-muted">The input of the last model call, {last?.lastCall.modelId ?? "unknown model"}.</p>
  </section>

  <section class="flex min-h-0 flex-col border-b border-studio-line px-4 py-3.5">
    <div class="mb-2 flex items-center gap-2">
      <h3 class="text-body-sm font-semibold">By turn</h3>
      <div class="ml-auto flex gap-1 text-xs" role="group" aria-label="Turn usage">
        <button type="button" class={["rounded-studio-xs px-1.5 py-0.5", !running ? "bg-studio-panel-soft text-studio-ink" : "text-studio-muted hover:text-studio-ink"]} aria-pressed={!running} onclick={() => (running = false)}>Each</button>
        <button type="button" class={["rounded-studio-xs px-1.5 py-0.5", running ? "bg-studio-panel-soft text-studio-ink" : "text-studio-muted hover:text-studio-ink"]} aria-pressed={running} onclick={() => (running = true)}>Running total</button>
      </div>
    </div>
    <ol class="grid max-h-64 gap-1.5 overflow-y-auto pr-1">
      {#each rows as row (row.id)}
        <li class="grid grid-cols-[2.25rem_1fr_auto] items-center gap-2 text-xs tabular-nums" title={`${formatTokens(row.input)} in · ${formatTokens(row.output)} out`}>
          <span class={row.failed ? "text-studio-danger" : "text-studio-muted"}>#{row.number}</span>
          <span class="relative h-2 overflow-hidden rounded-full bg-studio-panel-soft">
            <i class="absolute inset-y-0 bg-studio-accent/60" use:span={{ size: row.input / scale }}></i>
            <i class="absolute inset-y-0 bg-studio-accent" use:span={{ start: row.input / scale, size: row.output / scale }}></i>
          </span>
          <span class="text-studio-ink-soft">{formatTokens(row.input + row.output)}</span>
        </li>
      {/each}
    </ol>
    <p class="mt-2 flex gap-3 text-xs text-studio-muted"><span><i class="mr-1 inline-block size-2 rounded-full bg-studio-accent/60"></i>input</span><span><i class="mr-1 inline-block size-2 rounded-full bg-studio-accent"></i>output</span></p>
  </section>

  <section class="px-4 py-3.5">
    <h3 class={heading}>This session</h3>
    <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-xs tabular-nums">
      <dt class="text-studio-muted">Input</dt><dd class="text-right">{formatTokens(total.inputTokenCount)}</dd>
      <dt class="text-studio-muted">Cached input</dt><dd class="text-right">{formatTokens(total.cachedInputTokenCount)}</dd>
      <dt class="text-studio-muted">Output</dt><dd class="text-right">{formatTokens(total.outputTokenCount)}</dd>
      {#if total.reasoningTokenCount}<dt class="text-studio-muted">Reasoning</dt><dd class="text-right">{formatTokens(total.reasoningTokenCount)}</dd>{/if}
      <dt class="text-studio-muted">Turns</dt><dd class="text-right">{turns.length}</dd>
      {#if cost}<dt class="text-studio-muted">Cost</dt><dd class="text-right" title="Estimated at models.dev API prices.">≈{formatUsd(cost.usd)}{cost.complete ? "" : "+"}</dd>{/if}
    </dl>
  </section>
{/if}
