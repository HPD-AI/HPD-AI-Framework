import { estimateUsageCost, usageTokens, type ModelTokenPrice, type ThreadModelUsage } from "@hpd-research/hpd-agent-headless-ui-svelte";
import type { UsageDetails } from "@hpd-research/hpd-agent-client";
import type { ProviderModel } from "./provider-setup.ts";

/** Each provider's models.dev models, by provider key; null when the catalog couldn't be read. */
export type UsageCatalogs = Readonly<Record<string, readonly ProviderModel[] | null>>;

/** models.dev's per-million rates for one model, when the catalog has them. */
export function catalogPrice(catalogs: UsageCatalogs, providerKey: string | null, modelId: string | null): ModelTokenPrice | null {
  if (!providerKey || !modelId) return null;
  const cost = catalogs[providerKey]?.find(model => model.id === modelId)?.cost;
  return cost ? { input: cost.input, output: cost.output, cacheRead: cost.cacheRead } : null;
}

export function formatTokens(value: number): string {
  if (value >= 1_000_000) return `${Math.round(value / 100_000) / 10}M`;
  if (value >= 1000) return `${Math.round(value / 100) / 10}k`;
  return String(value);
}

export function formatUsd(usd: number): string {
  if (usd === 0) return "$0";
  if (usd < 0.01) return "<$0.01";
  return `$${usd < 10 ? usd.toFixed(2) : Math.round(usd)}`;
}

/** "2.4k tokens · ≈$0.03": the cost only when some model has a price, marked partial when not every one does. */
export function usageSummary(usage: UsageDetails, models: readonly ThreadModelUsage[], catalogs: UsageCatalogs): string {
  const cost = estimateUsageCost(models, (provider, model) => catalogPrice(catalogs, provider, model));
  const tokens = `${formatTokens(usageTokens(usage))} tokens`;
  return cost ? `${tokens} · ≈${formatUsd(cost.usd)}${cost.complete ? "" : "+"}` : tokens;
}

/** The breakdown shown on hover: tokens by kind, then each model with its calls. */
export function usageDetail(usage: UsageDetails, models: readonly ThreadModelUsage[]): string {
  const kinds = [
    `${formatTokens(usage.inputTokenCount ?? 0)} in${usage.cachedInputTokenCount ? ` (${formatTokens(usage.cachedInputTokenCount)} cached)` : ""}`,
    `${formatTokens(usage.outputTokenCount ?? 0)} out`,
    usage.reasoningTokenCount ? `${formatTokens(usage.reasoningTokenCount)} reasoning` : "",
  ].filter(Boolean).join(" · ");
  const byModel = models.map(model =>
    `${model.modelId ?? "unknown model"}: ${formatTokens(usageTokens(model.usage))} tokens, ${model.calls} ${model.calls === 1 ? "call" : "calls"}`);
  return [kinds, ...byModel, "Cost is estimated at models.dev API prices."].join("\n");
}
