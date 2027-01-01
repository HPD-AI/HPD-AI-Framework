from dataclasses import dataclass, field

from rooms.interval import Interval


@dataclass
class Booking:
    who: str
    time: Interval


@dataclass
class Room:
    name: str
    bookings: list[Booking] = field(default_factory=list)

    def book(self, who: str, start: int, end: int) -> None:
        self.bookings.append(Booking(who, Interval(start, end)))

    def times(self) -> list[Interval]:
        return [booking.time for booking in self.bookings]
