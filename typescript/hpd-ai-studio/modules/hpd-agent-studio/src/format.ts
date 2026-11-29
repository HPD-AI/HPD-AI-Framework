/** Relative time for recent moments, a short date otherwise. */
export function when(value: string | null | undefined): string {
  if (!value) return "";
  const parsed = new Date(value);
  if (Number.isNaN(parsed.valueOf())) return value;
  const seconds = Math.round((Date.now() - parsed.valueOf()) / 1000);
  if (seconds >= 0 && seconds < 45) return "Just now";
  if (seconds >= 0 && seconds < 3600) return `${Math.round(seconds / 60)} min ago`;
  if (seconds >= 0 && seconds < 86400) return `${Math.round(seconds / 3600)} h ago`;
  return parsed.toLocaleString([], { month: "short", day: "numeric", hour: "2-digit", minute: "2-digit" });
}

export function json(value: unknown): string {
  if (value === undefined || value === null) return "";
  if (typeof value === "string") return value;
  try { return JSON.stringify(value, null, 2); } catch { return String(value); }
}

export function message(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

export function count(value: number | null | undefined): string {
  if (value === null || value === undefined) return "—";
  if (value >= 1_000_000) return `${(value / 1_000_000).toFixed(value % 1_000_000 === 0 ? 0 : 1)}M`;
  if (value >= 10_000) return `${Math.round(value / 1000)}k`;
  return value.toLocaleString();
}

export function plural(value: number, one: string, many = `${one}s`): string {
  return `${value} ${value === 1 ? one : many}`;
}
