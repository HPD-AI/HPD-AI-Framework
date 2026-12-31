from __future__ import annotations

from dataclasses import dataclass


@dataclass
class Interval:
    """A time of the day in minutes, from start up to end."""

    start: int
    end: int

    def touches(self, other: Interval) -> bool:
        return self.start <= other.end and other.start <= self.end

    def extend(self, other: Interval) -> Interval:
        self.start = min(self.start, other.start)
        self.end = max(self.end, other.end)
        return self

    @property
    def minutes(self) -> int:
        return self.end - self.start
