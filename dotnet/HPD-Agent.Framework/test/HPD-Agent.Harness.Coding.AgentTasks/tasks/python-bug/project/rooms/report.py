from rooms.booking import Room
from rooms.interval import Interval
from rooms.merge import gaps, merge

DAY = Interval(8 * 60, 18 * 60)
CENTS_PER_MINUTE = 5


def used(room: Room) -> int:
    """How many minutes of the day somebody is in the room."""
    return sum(interval.minutes for interval in merge(room.times()))


def longest_gap(room: Room) -> int:
    return max((interval.minutes for interval in gaps(room.times(), DAY)), default=0)


def bills(room: Room) -> dict[str, int]:
    """What everybody pays, for the time they booked."""
    owed: dict[str, int] = {}
    for booking in room.bookings:
        owed[booking.who] = owed.get(booking.who, 0) + booking.time.minutes * CENTS_PER_MINUTE
    return owed


def day_report(room: Room) -> str:
    lines = [f"{room.name}: {used(room)} minutes used, longest gap {longest_gap(room)}"]
    lines += [f"{who} pays {cents / 100:.2f}" for who, cents in sorted(bills(room).items())]
    return "\n".join(lines)
