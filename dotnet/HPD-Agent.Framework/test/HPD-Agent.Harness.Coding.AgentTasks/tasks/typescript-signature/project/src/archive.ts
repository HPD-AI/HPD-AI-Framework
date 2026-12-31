import type { CalendarEvent } from "./event.js";
import { formatDay } from "./format.js";

/** File names for old events: "3-Mar-2026-Party". */
export const names = (events: CalendarEvent[]): string[] =>
  events.map((event) => [...formatDay(event.start, 0, "short", true).split(" "), event.title].join("-"));
