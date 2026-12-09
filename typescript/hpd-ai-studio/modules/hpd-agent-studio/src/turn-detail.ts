import type { ThreadStateSnapshot } from "@hpd-research/hpd-agent-headless-ui-svelte";

export type ThreadWorkGroup = ThreadStateSnapshot["projection"]["workGroups"][number];
type ToolCall = Extract<ThreadWorkGroup["parts"][number], { type: "tool" }>["tool"];

/** Every tool the turn called, grouped calls included, in call order. */
export function turnTools(group: ThreadWorkGroup): ToolCall[] {
  const tools: ToolCall[] = [];
  for (const part of group.parts) {
    if (part.type === "tool") tools.push(part.tool);
    else if (part.type === "tool-group") tools.push(...part.group.tools);
  }
  return tools.sort((a, b) => time(a.startTime) - time(b.startTime));
}

export interface TurnSegment {
  kind: "tool" | "model";
  /** Milliseconds from the turn's start. */
  start: number;
  end: number;
  /** The tools running in a tool segment. */
  tools: string[];
}

export interface TurnTimeline {
  /** The turn's length in milliseconds, so far when it is still working. */
  duration: number;
  segments: TurnSegment[];
}

/**
 * The turn as time spent in tools and time between them. Tool calls that overlap make one segment. The time between
 * tools is the model's: the runtime doesn't report model calls' times, so those segments are inferred.
 */
export function turnTimeline(group: ThreadWorkGroup, now: number): TurnTimeline | null {
  if (!group.startedAt) return null;
  const start = time(group.startedAt);
  const end = group.completedAt ? time(group.completedAt) : now;
  if (!Number.isFinite(start) || !Number.isFinite(end) || end < start) return null;
  const duration = end - start;
  const tools: TurnSegment[] = [];
  for (const tool of turnTools(group)) {
    const from = clamp(time(tool.startTime) - start, duration);
    const to = clamp((tool.endTime ? time(tool.endTime) : end) - start, duration);
    const last = tools.at(-1);
    if (last && from <= last.end) {
      last.end = Math.max(last.end, to);
      last.tools.push(tool.name);
    } else tools.push({ kind: "tool", start: from, end: Math.max(from, to), tools: [tool.name] });
  }
  const segments: TurnSegment[] = [];
  let at = 0;
  for (const tool of tools) {
    if (tool.start > at) segments.push({ kind: "model", start: at, end: tool.start, tools: [] });
    segments.push(tool);
    at = tool.end;
  }
  if (duration > at) segments.push({ kind: "model", start: at, end: duration, tools: [] });
  return { duration, segments };
}

export function toolDuration(tool: ToolCall, now: number): number {
  return Math.max(0, (tool.endTime ? time(tool.endTime) : now) - time(tool.startTime));
}

export function formatDuration(ms: number): string {
  if (ms < 1000) return `${Math.round(ms)}ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(ms < 10_000 ? 1 : 0)}s`;
  return `${Math.floor(ms / 60_000)}m ${Math.round((ms % 60_000) / 1000)}s`;
}

function time(value: Date | string | undefined | null): number {
  return value == null ? NaN : new Date(value).getTime();
}

function clamp(value: number, max: number): number {
  return Math.min(max, Math.max(0, value));
}
