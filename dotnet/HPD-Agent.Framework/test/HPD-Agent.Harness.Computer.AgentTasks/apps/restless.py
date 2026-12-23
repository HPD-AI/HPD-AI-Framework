#!/usr/bin/env python3
"""An app that changes by itself after Start: a value that moves, something it announces, a window that comes and goes, and a
question nobody asked for.

    restless.py <state.json>
"""
import json
import sys

import gi

gi.require_version("Gtk", "3.0")
gi.require_version("Atk", "1.0")
from gi.repository import Atk, GLib, GObject, Gtk  # noqa: E402

PATH = sys.argv[1]
state = {"kept": None, "log": []}


def save(event):
    state["log"].append(event)
    with open(PATH, "w", encoding="utf-8") as f:
        json.dump(state, f)


class App(Gtk.Window):
    def __init__(self):
        super().__init__(title="Uploads")
        self.set_default_size(500, 300)
        self.connect("destroy", Gtk.main_quit)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        self.add(box)
        self.status = Gtk.Label(label="Ready")
        self.clock = Gtk.Label(label="Clock: off")
        start = Gtk.Button(label="Start upload")
        start.connect("clicked", self.start)
        tick = Gtk.Button(label="Start clock")
        tick.connect("clicked", self.tick)
        for w in (self.status, self.clock, start, tick):
            box.pack_start(w, False, False, 0)
        self.seconds = 0

    def start(self, _):
        save("start")
        GLib.timeout_add(1500, self.halfway)
        GLib.timeout_add(2500, self.say)
        GLib.timeout_add(3500, self.toast)
        GLib.timeout_add(7000, self.ask)

    def halfway(self):
        self.status.set_text("Uploaded 4 of 5 files")

    def say(self):
        spoken = self.status.get_accessible()
        # The signal's name and form changed with ATK 2.50.
        if GObject.signal_lookup("notification", Atk.Object):
            spoken.emit("notification", "One file is too large", Atk.Live.POLITE)
        else:
            spoken.emit("announcement", "One file is too large")

    def toast(self):
        toast = Gtk.Window(title="Notice", transient_for=self)
        toast.add(Gtk.Label(label="Retrying video.mp4"))
        toast.show_all()
        GLib.timeout_add(1500, toast.destroy)

    def ask(self):
        ask = Gtk.MessageDialog(transient_for=self, text="Keep the 4 uploaded files?", title="Upload incomplete", buttons=Gtk.ButtonsType.YES_NO)
        ask.connect("response", self.answer)
        ask.show_all()

    def answer(self, ask, response):
        state["kept"] = response == Gtk.ResponseType.YES
        save("answer")
        ask.destroy()
        self.status.set_text("Done")

    def tick(self, _):
        self.seconds += 1
        self.clock.set_text(f"Clock: {self.seconds}")
        if _ is not None:
            GLib.timeout_add(1000, self.tick, None)
        return True


save("started")
App().show_all()
Gtk.main()
