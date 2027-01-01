import { formatDay, formatTime } from "./format.js";

export interface CalendarEvent {
  title: string;
  start: Date;
  end: Date;
}

export function describe(event: CalendarEvent, offset: number): string {
  const start = formatDay(event.start, offset, "long", true);
  const end = formatDay(event.end, offset, "long", true);
  const times = `${formatTime(event.start, offset)}-${formatTime(event.end, offset)}`;
  return start === end ? `${event.title}: ${start}, ${times}` : `${event.title}: ${start} to ${end}`;
}
