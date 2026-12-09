/**
 * The agent tabs above the Agent pages. Each tab scopes the pages to one agent, or to all agents when its id is
 * empty; the active tab's agent is the scope. Tabs are kept for the browser tab, so they outlive reloads and
 * sidebar navigation. Routes that declare an `agentId` query (traces, metrics, events) carry the scope in their
 * address, and opening such an address shows that agent.
 */
export interface AgentTabs {
  readonly tabs: readonly string[];
  readonly active: number;
}

const key = "hpd.agent.studio.tabs";
const single: AgentTabs = { tabs: [""], active: 0 };

export function readAgentTabs(query: Readonly<Record<string, string>> = {}): AgentTabs {
  let value = single;
  try {
    const stored = JSON.parse(globalThis.sessionStorage.getItem(key) ?? "null") as Partial<AgentTabs> | null;
    if (Array.isArray(stored?.tabs) && stored.tabs.length > 0 && stored.tabs.every(item => typeof item === "string")
      && Number.isInteger(stored.active) && stored.active! >= 0 && stored.active! < stored.tabs.length)
      value = { tabs: stored.tabs, active: stored.active! };
  } catch { /* Storage is unavailable or holds something else: one tab for all agents. */ }
  return query.agentId ? showAgent(value, query.agentId) : value;
}

export function writeAgentTabs(value: AgentTabs): void {
  try { globalThis.sessionStorage.setItem(key, JSON.stringify(value)); } catch { /* The tabs last until the next page load. */ }
}

export function scopeOf(value: AgentTabs): string {
  return value.tabs[value.active] ?? "";
}

/** Shows an agent: its tab, when one is open; otherwise the active tab switches to it. */
export function showAgent(value: AgentTabs, agentId: string): AgentTabs {
  if (scopeOf(value) === agentId) return value;
  const open = value.tabs.indexOf(agentId);
  return open >= 0 ? { ...value, active: open } : { ...value, tabs: value.tabs.map((item, index) => index === value.active ? agentId : item) };
}

/** After an agent is deleted, the tabs that showed it show all agents. */
export function forgetAgent(agentId: string): void {
  const value = readAgentTabs();
  writeAgentTabs({ ...value, tabs: value.tabs.map(item => item === agentId ? "" : item) });
}

/** Closes a tab; closing the active one activates its neighbour. The last tab stays open. */
export function closeTab(value: AgentTabs, index: number): AgentTabs {
  if (value.tabs.length === 1) return value;
  const tabs = value.tabs.filter((_, position) => position !== index);
  const active = index < value.active || (index === value.active && index === tabs.length) ? value.active - 1 : value.active;
  return { tabs, active: Math.min(active, tabs.length - 1) };
}
