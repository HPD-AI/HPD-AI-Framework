import type { ThreadToolGroup, ThreadWorkPart, ThreadWorkToolGroupPart, ToolCall } from './types.js';

export interface ToolGroupOptions {
  /**
   * The fewest consecutive tool calls that become a group. Default 2: a lone call stays a call. 1 makes every run a
   * group, so a run that grows from one call to several only changes its text instead of turning into another row.
   */
  minSize?: number;
}

/**
 * Folds each run of consecutive tool calls in a turn's work into one `tool-group` part, so five quick calls read as
 * one row ("Used 5 tools") instead of five. A call stays on its own when anything else (reasoning, reply text, a
 * warning) sits between it and the next call. A model step that wrote no text leaves an empty draft between its calls
 * and the next step's; such drafts show nothing, so they are dropped and do not split a run.
 *
 * The group's id comes from its first call, which never changes while the run grows, so a renderer keyed by part id
 * keeps the group's open or closed state as calls arrive.
 *
 * Calls an extension claimed (`ToolCall.claimedBy`) are dropped and do not split a run.
 */
export function groupToolParts(parts: readonly ThreadWorkPart[], options: ToolGroupOptions = {}): ThreadWorkPart[] {
  const minSize = Math.max(1, options.minSize ?? 2);
  const result: ThreadWorkPart[] = [];
  let run: ToolCall[] = [];
  let runParts: ThreadWorkPart[] = [];

  const flush = () => {
    if (run.length >= minSize) result.push(createToolGroupPart(run));
    else result.push(...runParts);
    run = [];
    runParts = [];
  };

  for (const part of parts) {
    if (isBlankDraft(part) || (part.type === 'tool' && part.tool.claimedBy !== undefined)) continue;
    if (part.type === 'tool') {
      run.push(part.tool);
      runParts.push(part);
      continue;
    }
    flush();
    result.push(part);
  }
  flush();
  return result;
}

/** A draft with no text yet: a model step that only called tools, or a reply that has not started. */
export function isBlankDraft(part: ThreadWorkPart): boolean {
  return part.type === 'assistant-draft' && part.message.content.trim() === '';
}

export function createToolGroupPart(tools: readonly ToolCall[]): ThreadWorkToolGroupPart {
  const group = createToolGroup(tools);
  return { type: 'tool-group', id: group.id, group };
}

export function createToolGroup(tools: readonly ToolCall[]): ThreadToolGroup {
  if (tools.length === 0) throw new Error('A tool group needs at least one call.');
  const status = toolGroupStatus(tools);
  const count = tools.length;
  return {
    id: `tool-group:${tools[0]!.callId}`,
    // Only the first word changes as the run finishes, so the row keeps its width.
    label: `${status === 'active' ? 'Using' : status === 'cancelled' ? 'Stopped ·' : 'Used'} ${count} ${count === 1 ? 'tool' : 'tools'}`,
    summary: summarizeToolNames(tools),
    status,
    tools: [...tools],
    openByDefault: status === 'error',
  };
}

function toolGroupStatus(tools: readonly ToolCall[]): ThreadToolGroup['status'] {
  if (tools.some((tool) => tool.status === 'error')) return 'error';
  if (tools.some((tool) => tool.status === 'pending' || tool.status === 'executing')) return 'active';
  if (tools.some((tool) => tool.status === 'cancelled')) return 'cancelled';
  return 'complete';
}

/** `multiply ×2, add, divide`: names in the order first called, with repeats counted. */
function summarizeToolNames(tools: readonly ToolCall[]): string {
  const counts = new Map<string, number>();
  for (const tool of tools) counts.set(tool.name, (counts.get(tool.name) ?? 0) + 1);
  return [...counts].map(([name, count]) => (count > 1 ? `${name} ×${count}` : name)).join(', ');
}
