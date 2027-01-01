from collections.abc import Iterable

from rooms.interval import Interval


def merge(intervals: Iterable[Interval]) -> list[Interval]:
    """The same times without overlaps, in order."""
    merged: list[Interval] = []
    for interval in sorted(intervals, key=lambda i: (i.start, i.end)):
        if merged and merged[-1].touches(interval):
            merged[-1].extend(interval)
        else:
            merged.append(interval)
    return merged


def gaps(busy: Iterable[Interval], day: Interval) -> list[Interval]:
    """What is left of the day."""
    free: list[Interval] = []
    at = day.start
    for interval in merge(busy):
        if interval.start > at:
            free.append(Interval(at, interval.start))
        at = max(at, interval.end)
    if at < day.end:
        free.append(Interval(at, day.end))
    return free
