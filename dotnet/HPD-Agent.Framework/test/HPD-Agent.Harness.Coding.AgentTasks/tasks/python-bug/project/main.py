from rooms.booking import Room
from rooms.report import day_report

room = Room("Blue")
room.book("ada", 9 * 60, 10 * 60)
room.book("bob", 9 * 60 + 30, 11 * 60)
room.book("eve", 14 * 60, 15 * 60)
print(day_report(room))
