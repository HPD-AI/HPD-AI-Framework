from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True, order=True)
class Money:
    """An amount in cents, so that nothing is lost to rounding."""

    cents: int

    @staticmethod
    def of(text: str) -> Money:
        whole, _, part = text.partition(".")
        return Money(int(whole) * 100 + int((part + "00")[:2]))

    def __add__(self, other: Money) -> Money:
        return Money(self.cents + other.cents)

    def __sub__(self, other: Money) -> Money:
        return Money(self.cents - other.cents)

    def times(self, count: int) -> Money:
        return Money(self.cents * count)

    def percent(self, percent: int) -> Money:
        """That part of the amount, half a cent rounded up."""
        return Money((self.cents * percent + 50) // 100)

    def __str__(self) -> str:
        return f"{self.cents // 100}.{self.cents % 100:02}"
