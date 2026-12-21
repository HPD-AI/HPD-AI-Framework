#!/usr/bin/env python3
"""What agents met in a real GTK 3 app and the main fixture does not have: a dialog run inside a button's handler, a
disabled button, a field and a dropdown named only by the label linked to them."""
import gi

gi.require_version("Gtk", "3.0")
from gi.repository import Gtk  # noqa: E402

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
    dialog.destroy()
    status.set_text("Answer: accepted" if answer == Gtk.ResponseType.YES else "Answer: refused")


button = Gtk.Button(label="Ask")
button.connect("clicked", ask)
grid.attach(button, 0, 0, 1, 1)
off = Gtk.Button(label="Unavailable", sensitive=False)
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
win.show_all()
Gtk.main()
