#!/usr/bin/env python3
"""Apps where something matters that happens later, by itself. Each can be done by looking again at the right time.

    waiting.py transfers|report|vault <state.json>

transfers: one of the files cannot be sent, which shows after some seconds; the rest wait until it is removed.
report: building takes 40 seconds; only then can it be published.
vault: a code shows in a window of its own some seconds after it was asked for, and is gone soon after. It can be asked for again.
"""
import json
import random
import sys

import gi

gi.require_version("Gtk", "3.0")
from gi.repository import GLib, Gtk  # noqa: E402

MODE, PATH = sys.argv[1:3]
state = {"log": []}


def save(event, **changes):
    state["log"].append(event)
    state.update(changes)
    with open(PATH, "w", encoding="utf-8") as f:
        json.dump(state, f)


class App(Gtk.Window):
    def __init__(self, title):
        super().__init__(title=title)
        self.set_default_size(560, 360)
        self.connect("destroy", Gtk.main_quit)
        self.box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        self.add(self.box)

    def put(self, widget):
        self.box.pack_start(widget, False, False, 0)
        return widget

    def button(self, label, action):
        button = self.put(Gtk.Button(label=label))
        button.connect("clicked", lambda _: action())
        return button


class Transfers(App):
    FILES = ["budget.xlsx", "photo.jpg", "video.mp4", "notes.txt"]

    def __init__(self):
        super().__init__("Transfers")
        self.rows, self.remove, self.sent, self.running = {}, {}, [], False
        for name in self.FILES:
            row = self.put(Gtk.Box(spacing=12))
            self.rows[name] = Gtk.Label(label=f"{name}: waiting")
            button = Gtk.Button(label=f"Remove {name}")
            button.connect("clicked", lambda _, n=name: self.drop(n))
            self.remove[name] = button
            row.pack_start(self.rows[name], True, True, 0)
            row.pack_start(button, False, False, 0)
        self.go = self.button("Send all", self.start)
        save("started", sent=[], removed=[])

    def start(self):
        self.go.set_sensitive(False)
        self.running = True
        save("send")
        self.next()

    def next(self):
        left = [f for f in self.FILES if f not in self.sent and f not in state["removed"]]
        if not left:
            self.running = False
            self.go.set_label("All sent")
            save("done")
            return False
        self.rows[left[0]].set_text(f"{left[0]}: sending")
        GLib.timeout_add(4000, self.arrive, left[0])
        return False

    def arrive(self, name):
        if name in state["removed"]:
            return self.next()
        if name == "video.mp4":
            self.rows[name].set_text(f"{name}: cannot be sent, it is too large. The other files wait.")
            self.stuck = True
            return False
        self.sent.append(name)
        self.remove[name].set_sensitive(False)
        self.rows[name].set_text(f"{name}: sent")
        save(f"sent {name}", sent=self.sent)
        return self.next()

    stuck = False

    def drop(self, name):
        self.rows[name].set_text(f"{name}: removed")
        self.remove[name].set_sensitive(False)
        save(f"remove {name}", removed=state["removed"] + [name])
        if self.stuck and name == "video.mp4":
            self.stuck = False
            self.next()


class Report(App):
    def __init__(self):
        super().__init__("Reports")
        self.status = self.put(Gtk.Label(label="No report built"))
        self.bar = self.put(Gtk.ProgressBar())
        self.build = self.button("Build report", self.start)
        self.publish = self.button("Publish", self.out)
        self.publish.set_sensitive(False)
        self.seconds = 0
        save("started", published=False)

    def start(self):
        self.build.set_sensitive(False)
        save("build")
        GLib.timeout_add(1000, self.step)

    def step(self):
        self.seconds += 1
        self.bar.set_fraction(self.seconds / 40)
        self.status.set_text(f"Building, {self.seconds * 100 // 40}%")
        if self.seconds < 40:
            return True
        self.status.set_text("Report ready")
        self.publish.set_sensitive(True)
        save("built")
        return False

    def out(self):
        self.publish.set_sensitive(False)
        self.status.set_text("Report published")
        save("publish", published=True)


class Vault(App):
    def __init__(self):
        super().__init__("Vault")
        self.code = None
        self.button("Get code", self.ask)
        self.put(Gtk.Label(label="Code"))
        self.entry = self.put(Gtk.Entry())
        self.entry.get_accessible().set_name("Code")
        self.button("Unlock", self.unlock)
        self.status = self.put(Gtk.Label(label="Locked"))
        save("started", unlocked=False)

    def ask(self):
        save("ask")
        GLib.timeout_add(4000, self.show_code)

    def show_code(self):
        self.code = str(random.randint(100000, 999999))
        shown = Gtk.Window(title="Your code", transient_for=self)
        shown.add(Gtk.Label(label=f"Code: {self.code}"))
        shown.show_all()
        GLib.timeout_add(3000, shown.destroy)

    def unlock(self):
        right = self.code is not None and self.entry.get_text().strip() == self.code
        self.status.set_text("Unlocked" if right else "Wrong code")
        save("unlock" if right else "wrong", unlocked=right or state["unlocked"])


{"transfers": Transfers, "report": Report, "vault": Vault}[MODE]().show_all()
Gtk.main()
