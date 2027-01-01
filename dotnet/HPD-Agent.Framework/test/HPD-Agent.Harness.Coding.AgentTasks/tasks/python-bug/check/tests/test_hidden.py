import unittest

from rooms.booking import Room
from rooms.interval import Interval
from rooms.merge import gaps, merge
from rooms.report import bills, day_report, used


def room():
    made = Room("Blue")
    made.book("ada", 540, 600)
    made.book("bob", 570, 660)
    made.book("eve", 840, 900)
    return made


class Hidden(unittest.TestCase):
    def test_report(self):
        text = "Blue: 180 minutes used, longest gap 180\nada pays 3.00\nbob pays 4.50\neve pays 3.00"
        blue = room()
        self.assertEqual(text, day_report(blue))
        self.assertEqual(text, day_report(blue))

    def test_nothing_is_changed(self):
        times = [Interval(0, 5), Interval(3, 9)]
        self.assertEqual([Interval(0, 9)], merge(times))
        self.assertEqual([Interval(9, 10)], gaps(times, Interval(0, 10)))
        self.assertEqual([Interval(0, 5), Interval(3, 9)], times)
        blue = room()
        used(blue)
        self.assertEqual({"ada": 300, "bob": 450, "eve": 300}, bills(blue))
