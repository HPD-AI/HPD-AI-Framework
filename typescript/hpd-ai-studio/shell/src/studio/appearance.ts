export type Appearance = 'system' | 'light' | 'dark';
const storageKey = 'hpd-studio-appearance';
let preference: Appearance = 'system';
let systemScheme: MediaQueryList | undefined;

export function getAppearance(): Appearance { return preference; }

function applyAppearance(): void {
  document.documentElement.dataset.theme = preference === 'system'
    ? (systemScheme?.matches ? 'dark' : 'light') : preference;
}

export function setAppearance(value: Appearance): void {
  preference = value;
  try { localStorage.setItem(storageKey, value); } catch { /* Storage may be disabled. */ }
  applyAppearance();
}

export function initializeAppearance(): void {
  try {
    const saved = localStorage.getItem(storageKey);
    if (saved === 'light' || saved === 'dark' || saved === 'system') preference = saved;
  } catch { /* Keep the system default when storage is unavailable. */ }
  systemScheme = globalThis.matchMedia?.('(prefers-color-scheme: dark)');
  systemScheme?.addEventListener('change', applyAppearance);
  applyAppearance();
}
