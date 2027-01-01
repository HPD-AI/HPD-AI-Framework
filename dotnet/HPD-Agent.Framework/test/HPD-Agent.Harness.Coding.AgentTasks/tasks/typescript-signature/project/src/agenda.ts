import type { CalendarEvent } from "./event.js";
import { formatDay } from "./format.js";

type Writer = (day: Date) => string;

/** The titles of each day, under the day. */
export function agenda(events: CalendarEvent[], offset: number, write: Writer = (day) => formatDay(day, offset, "short", false)): string {
  const days = new Map<string, string[]>();
  for (const event of [...events].sort((a, b) => a.start.getTime() - b.start.getTime())) {
    const day = write(event.start);
    days.set(day, [...(days.get(day) ?? []), event.title]);
  }
  return [...days].map(([day, titles]) => `${day}: ${titles.join(", ")}`).join("\n");
}

export function yearAgenda(events: CalendarEvent[], offset: number): string {
  return agenda(events, offset, (day) => formatDay(day, offset, "short", true));
}
