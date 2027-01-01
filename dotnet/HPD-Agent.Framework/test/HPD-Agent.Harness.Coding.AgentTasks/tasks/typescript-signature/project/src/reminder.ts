import type { CalendarEvent } from "./event.js";
import { formatDay as writeDay } from "./format.js";

const DAY = 24 * 60 * 60_000;

export function reminder(event: CalendarEvent, now: Date, offset: number): string {
  const today = writeDay(now, offset, "short", true);
  const tomorrow = writeDay(new Date(now.getTime() + DAY), offset, "short", true);
  const start = writeDay(event.start, offset, "short", true);
  return `${event.title} is ${start === today ? "today" : start === tomorrow ? "tomorrow" : "on " + writeDay(event.start, offset, "short", false)}`;
}
