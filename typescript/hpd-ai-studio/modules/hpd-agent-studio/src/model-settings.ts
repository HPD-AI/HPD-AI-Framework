import type { RunChatClientConfig } from "@hpd-research/hpd-agent-client";
import type { ProviderModel } from "./provider-setup.ts";

/** How hard the model reasons. `off` asks for no reasoning; Codex treats it as low. */
export type ReasoningLevel = "off" | "low" | "medium" | "high" | "xhigh";
/** How much of its reasoning the model returns. */
export type ReasoningOutputLevel = "none" | "summary" | "full";

/**
 * Per-run chat settings, chosen beside the model in the composer and sent as part of `runConfig.clients.chat` with
 * every message. Each one left unset keeps what the agent's definition says. They are the provider-agnostic chat
 * options, so they apply to any model; only reasoning depends on the model reasoning at all.
 */
export interface RunModelSettings {
  readonly reasoning?: ReasoningLevel;
  readonly reasoningOutput?: ReasoningOutputLevel;
  readonly temperature?: number;
  readonly maxOutputTokens?: number;
  readonly topP?: number;
  readonly topK?: number;
  readonly frequencyPenalty?: number;
  readonly presencePenalty?: number;
  readonly seed?: number;
  readonly stopSequences?: readonly string[];
}

export const reasoningLevels: readonly { id: ReasoningLevel; label: string }[] = [
  { id: "off", label: "Off" },
  { id: "low", label: "Low" },
  { id: "medium", label: "Medium" },
  { id: "high", label: "High" },
  { id: "xhigh", label: "Extra high" },
];

export const reasoningOutputLevels: readonly { id: ReasoningOutputLevel; label: string }[] = [
  { id: "none", label: "None" },
  { id: "summary", label: "Summary" },
  { id: "full", label: "Full" },
];

/** The settings under More: accepted by fewer models, so a run may fail with the provider's error. */
export const moreKeys = ["reasoningOutput", "topP", "topK", "frequencyPenalty", "presencePenalty", "seed", "stopSequences"] as const;

/** What the catalog says about the model. Unlisted models are treated as reasoning, so nothing is hidden. */
export interface ModelSettingsSurface {
  readonly known: boolean;
  readonly reasoning: boolean;
  /** False only when the catalog says the model takes no temperature: a hint, the setting still applies. */
  readonly temperature: boolean;
  /** The model's output limit, when the catalog gives one. */
  readonly outputLimit: number | null;
}

export function settingsSurface(model: ProviderModel | null): ModelSettingsSurface {
  if (!model) return { known: false, reasoning: true, temperature: true, outputLimit: null };
  return {
    known: true,
    reasoning: model.reasoning,
    temperature: model.temperature,
    outputLimit: model.maxOutputTokens && model.maxOutputTokens > 0 ? model.maxOutputTokens : null,
  };
}

/**
 * The settings sent for this model: reasoning is left out for a model the catalog says doesn't reason (it stays
 * chosen for the next one), and max output is held to the model's limit. Everything else applies as chosen.
 */
export function applicableSettings(settings: RunModelSettings, surface: ModelSettingsSurface): RunModelSettings {
  const { reasoning, reasoningOutput, maxOutputTokens, ...rest } = settings;
  return {
    ...rest,
    ...(surface.reasoning && reasoning ? { reasoning } : {}),
    ...(surface.reasoning && reasoningOutput ? { reasoningOutput } : {}),
    ...(maxOutputTokens !== undefined
      ? { maxOutputTokens: surface.outputLimit ? Math.min(maxOutputTokens, surface.outputLimit) : maxOutputTokens }
      : {}),
  };
}

export function hasSettings(settings: RunModelSettings): boolean {
  return Object.values(settings).some(value => value !== undefined);
}

export function moreCount(settings: RunModelSettings): number {
  return moreKeys.filter(key => settings[key] !== undefined).length;
}

// A run's chat config names Microsoft.Extensions.AI's reasoning enums by member name, not number.
const effortNames = { off: "None", low: "Low", medium: "Medium", high: "High", xhigh: "ExtraHigh" } as const satisfies Record<ReasoningLevel, string>;
const outputNames = { none: "None", summary: "Summary", full: "Full" } as const satisfies Record<ReasoningOutputLevel, string>;

/** The `clients.chat` fields for these settings. */
export function chatSettings(settings: RunModelSettings): RunChatClientConfig {
  const reasoning = {
    ...(settings.reasoning ? { effort: effortNames[settings.reasoning] } : {}),
    ...(settings.reasoningOutput ? { output: outputNames[settings.reasoningOutput] } : {}),
  };
  return {
    ...(Object.keys(reasoning).length > 0 ? { reasoning } : {}),
    ...(settings.temperature !== undefined ? { temperature: settings.temperature } : {}),
    ...(settings.maxOutputTokens !== undefined ? { maxOutputTokens: settings.maxOutputTokens } : {}),
    ...(settings.topP !== undefined ? { topP: settings.topP } : {}),
    ...(settings.topK !== undefined ? { topK: settings.topK } : {}),
    ...(settings.frequencyPenalty !== undefined ? { frequencyPenalty: settings.frequencyPenalty } : {}),
    ...(settings.presencePenalty !== undefined ? { presencePenalty: settings.presencePenalty } : {}),
    ...(settings.seed !== undefined ? { seed: settings.seed } : {}),
    ...(settings.stopSequences?.length ? { stopSequences: [...settings.stopSequences] } : {}),
  };
}

/** A short label for the composer chip: "Medium · temp 0.7 · 16k max · +2", or "" when nothing is set. */
export function settingsLabel(settings: RunModelSettings): string {
  const more = moreCount(settings);
  return [
    settings.reasoning ? reasoningLevels.find(level => level.id === settings.reasoning)?.label ?? "" : "",
    settings.temperature !== undefined ? `temp ${settings.temperature}` : "",
    settings.maxOutputTokens !== undefined ? `${compact(settings.maxOutputTokens)} max` : "",
    more > 0 ? `+${more}` : "",
  ].filter(Boolean).join(" · ");
}

function compact(value: number): string {
  return value >= 1000 ? `${Math.round(value / 100) / 10}k` : String(value);
}

/** Reads settings kept from an earlier visit, dropping anything malformed. */
export function readSettings(value: unknown): RunModelSettings {
  if (!value || typeof value !== "object") return {};
  const item = value as Record<string, unknown>;
  const inRange = (raw: unknown, min: number, max: number, integer = false): number | undefined =>
    typeof raw === "number" && Number.isFinite(raw) && raw >= min && raw <= max && (!integer || Number.isInteger(raw)) ? raw : undefined;
  const pick = <T extends string>(raw: unknown, levels: readonly { id: T }[]): T | undefined =>
    levels.some(level => level.id === raw) ? raw as T : undefined;
  const stops = Array.isArray(item.stopSequences)
    ? item.stopSequences.filter((stop): stop is string => typeof stop === "string" && stop.length > 0) : [];
  const read: RunModelSettings = {
    reasoning: pick(item.reasoning, reasoningLevels),
    reasoningOutput: pick(item.reasoningOutput, reasoningOutputLevels),
    temperature: inRange(item.temperature, 0, 2),
    maxOutputTokens: inRange(item.maxOutputTokens, 1, Number.MAX_SAFE_INTEGER, true),
    topP: inRange(item.topP, 0, 1),
    topK: inRange(item.topK, 1, Number.MAX_SAFE_INTEGER, true),
    frequencyPenalty: inRange(item.frequencyPenalty, -2, 2),
    presencePenalty: inRange(item.presencePenalty, -2, 2),
    seed: inRange(item.seed, Number.MIN_SAFE_INTEGER, Number.MAX_SAFE_INTEGER, true),
    stopSequences: stops.length > 0 ? stops : undefined,
  };
  return Object.fromEntries(Object.entries(read).filter(([, entry]) => entry !== undefined)) as RunModelSettings;
}
