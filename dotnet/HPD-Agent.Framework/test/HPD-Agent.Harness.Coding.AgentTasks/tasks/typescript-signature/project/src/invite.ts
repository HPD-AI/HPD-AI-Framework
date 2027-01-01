import type { CalendarEvent } from "./event.js";
import * as format from "./format.js";

export function invite(event: CalendarEvent, guest: string, offset = 0): string {
  return `Dear ${guest}, please come to ${event.title} on ${format.formatDay(event.start, offset, "long", false)} at ${format.formatTime(event.start, offset)}.`;
}
