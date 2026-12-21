#!/usr/bin/env python3
"""One application with several windows: a large document, a small Find window, and two windows with the same title.
Input and captures meant for one must never reach another. Each window has one field and a button that says it was clicked."""
import gi

gi.require_version("Gtk", "3.0")
from gi.repository import Gtk  # noqa: E402


def window(title, field, x, y, width, height):
    win = Gtk.Window(title=title)
    win.connect("destroy", Gtk.main_quit)
    win.set_default_size(width, height)
    win.move(x, y)
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL)
    entry = Gtk.Entry()
    entry.get_accessible().set_name(field)
    button = Gtk.Button(label=f"{field} button")
    button.connect("clicked", lambda b: b.set_label(f"{field} clicked"))
    box.pack_start(entry, False, False, 0)
    box.pack_start(button, False, False, 0)
    win.add(box)
    win.show_all()
    entry.grab_focus()


window("Find", "Find what", 700, 40, 260, 120)
window("Untitled", "First", 40, 560, 280, 130)
window("Untitled", "Second", 400, 560, 280, 130)
window("Notes", "Body", 40, 40, 600, 420)
Gtk.main()
