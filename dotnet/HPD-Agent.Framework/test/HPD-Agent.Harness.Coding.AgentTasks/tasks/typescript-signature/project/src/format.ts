export type Style = "short" | "long";

const MONTHS = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];

/** Writes a day. The offset is in minutes from UTC. */
export function formatDay(day: Date, offset: number, style: Style, year: boolean): string {
  const local = new Date(day.getTime() + offset * 60_000);
  const month = MONTHS[local.getUTCMonth()]!;
  const text = `${local.getUTCDate()} ${style === "short" ? month.slice(0, 3) : month}`;
  return year ? `${text} ${local.getUTCFullYear()}` : text;
}

export function formatTime(day: Date, offset: number): string {
  return new Date(day.getTime() + offset * 60_000).toISOString().slice(11, 16);
}
