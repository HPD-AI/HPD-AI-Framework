#!/usr/bin/env python3
"""What agents met in a real GTK 3 app and the main fixture does not have: a dialog run inside a button's handler, a
disabled button, a field and a dropdown named only by the label linked to them, a table whose rows are selected, and one
the app draws itself, whose cells are placed from the table's corner instead of the screen's."""
import time

import gi

for name, version in (("Atk", "1.0"), ("Gdk", "3.0"), ("Gtk", "3.0")):
    gi.require_version(name, version)
from gi.repository import Atk, Gdk, Gtk  # noqa: E402

win = Gtk.Window(title="Toolkit fixture")
win.connect("destroy", Gtk.main_quit)
grid = Gtk.Grid(row_spacing=6, column_spacing=6)
win.add(grid)
status = Gtk.Label(label="Answer: none")


def ask(_button):
    dialog = Gtk.MessageDialog(transient_for=win, modal=True, message_type=Gtk.MessageType.QUESTION, text="Go on?")
    dialog.add_button("Refuse", Gtk.ResponseType.NO)
    dialog.add_button("Accept", Gtk.ResponseType.YES)
    answer = dialog.run()  # does not return, nor does the handler, until the dialog is answered
    time.sleep(0.05)  # an app at work: the dialog is still there when the press returns
    dialog.destroy()
    status.set_text("Answer: accepted" if answer == Gtk.ResponseType.YES else "Answer: refused")


button = Gtk.Button(label="Ask")
button.connect("clicked", ask)
grid.attach(button, 0, 0, 1, 1)
off = Gtk.Button(label="Unavailable", sensitive=False, tooltip_text="Only on weekdays")
grid.attach(off, 1, 0, 1, 1)
city = Gtk.Label(label="City")
entry = Gtk.Entry()
city.set_mnemonic_widget(entry)
grid.attach(city, 0, 1, 1, 1)
grid.attach(entry, 1, 1, 1, 1)
plan = Gtk.Label(label="Plan")
combo = Gtk.ComboBoxText()
for name in ("Free", "Team", "Business"):
    combo.append_text(name)
combo.set_active(0)
plan.set_mnemonic_widget(combo)
grid.attach(plan, 0, 2, 1, 1)
grid.attach(combo, 1, 2, 1, 1)
grid.attach(status, 0, 3, 2, 1)
store = Gtk.ListStore(int, str)
for n in range(1, 31):
    store.append([n, f"Item {n}"])
table = Gtk.TreeView(model=store)
for i, title in enumerate(("Number", "Item")):
    table.append_column(Gtk.TreeViewColumn(title, Gtk.CellRendererText(), text=i))
table.get_selection().set_mode(Gtk.SelectionMode.MULTIPLE)
chosen = Gtk.Label(label="Chosen: none")


def on_chosen(selection):
    model, paths = selection.get_selected_rows()
    chosen.set_text("Chosen: " + ", ".join(model[p][1] for p in paths))


table.get_selection().connect("changed", on_chosen)
scroll = Gtk.ScrolledWindow(min_content_height=120)
scroll.add(table)
grid.attach(scroll, 0, 4, 2, 1)
grid.attach(chosen, 0, 5, 2, 1)
CELL = (80, 20)
drawn = Gtk.Label(label="Drawn: none")


class CellAccessible(Gtk.WidgetAccessible, Atk.Component):
    """Asked for the screen, it answers from the table's corner; asked for the window, right."""

    def do_get_extents(self, kind):
        cell = self.get_widget()
        x, y = (0, 0) if kind == Atk.CoordType.SCREEN else cell.get_parent().get_accessible().get_extents(kind)[:2]
        return x, y + cell.index * CELL[1], *CELL


class Cell(Gtk.DrawingArea):
    def __init__(self, index):
        super().__init__(width_request=CELL[0], height_request=CELL[1])
        self.index = index
        self.get_accessible().set_name(f"Drawn {index + 1}")
        self.add_events(Gdk.EventMask.BUTTON_PRESS_MASK)
        self.connect("button-press-event", lambda *_: drawn.set_text(f"Drawn: {index + 1}"))


Cell.set_accessible_type(CellAccessible)
cells = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, halign=Gtk.Align.START)
for n in range(3):
    cells.add(Cell(n))
grid.attach(cells, 0, 6, 2, 1)
grid.attach(drawn, 0, 7, 2, 1)
win.show_all()
Gtk.main()
