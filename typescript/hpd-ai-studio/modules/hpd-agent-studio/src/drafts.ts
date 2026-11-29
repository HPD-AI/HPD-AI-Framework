/**
 * Keeps unsaved page state in this tab's session storage. The shell can mount a page again while it refreshes its
 * session, so an edit in progress, and which view of an agent was open, survive that and a reload. Nothing here is
 * sent anywhere; a value that cannot be read is treated as absent.
 */
const prefix = "hpd.agent.studio.draft.v1.";

export function readDraft<T>(key: string): T | null {
  try {
    const raw = globalThis.sessionStorage?.getItem(prefix + key);
    return raw ? JSON.parse(raw) as T : null;
  } catch {
    return null;
  }
}

export function writeDraft(key: string, value: unknown): void {
  try { globalThis.sessionStorage?.setItem(prefix + key, JSON.stringify(value)); } catch { /* storage is optional */ }
}

export function clearDraft(key: string): void {
  try { globalThis.sessionStorage?.removeItem(prefix + key); } catch { /* storage is optional */ }
}
