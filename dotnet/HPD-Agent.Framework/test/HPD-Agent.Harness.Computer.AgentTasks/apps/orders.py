#!/usr/bin/env python3
"""The task app: a small orders desk whose real state is a JSON file, so a task is judged by what the app did.

    orders.py <state.json>

Every change is written at once: the values that matter, and a log of what was activated. The picture has no accessible
children on purpose: its shapes can only be found by looking at them.
"""
import json
import sys

import gi

gi.require_version("Gtk", "3.0")
from gi.repository import GdkPixbuf, Gtk  # noqa: E402

PATH = sys.argv[1]
NAMES = ["Ada", "Ben", "Chen", "Dina", "Eli", "Fatou", "Goran", "Hana", "Ivan", "Jun"]
state = {
    "orders": {str(i): "open" for i in range(1, 61)},
    "customer": None, "density": "Comfortable", "shape": None, "opened": None, "log": [],
}


def save(event):
    state["log"].append(event)
    with open(PATH, "w", encoding="utf-8") as f:
        json.dump(state, f)


class App(Gtk.Window):
    def __init__(self):
        super().__init__(title="Orders")
        self.set_default_size(900, 640)
        self.connect("destroy", Gtk.main_quit)
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        self.add(box)
        box.pack_start(self.menubar(), False, False, 0)
        tabs = Gtk.Notebook()
        tabs.append_page(self.orders(), Gtk.Label(label="Orders"))
        tabs.append_page(self.customer(), Gtk.Label(label="New customer"))
        tabs.append_page(self.shapes(), Gtk.Label(label="Shapes"))
        box.pack_start(tabs, True, True, 0)
        self.status = Gtk.Label(label="Ready", xalign=0)
        box.pack_start(self.status, False, False, 4)
        save("started")

    def say(self, text):
        self.status.set_text(text)

    def menubar(self):
        bar = Gtk.MenuBar()
        view = Gtk.MenuItem(label="View")
        menu = Gtk.Menu()
        density = Gtk.MenuItem(label="Density")
        sub = Gtk.Menu()
        for name in ("Comfortable", "Compact", "Tiny"):
            item = Gtk.MenuItem(label=name)
            item.connect("activate", self.on_density, name)
            sub.append(item)
        density.set_submenu(sub)
        menu.append(density)
        theme = Gtk.MenuItem(label="Theme")
        themes = Gtk.Menu()
        for name in ("Light", "Dark"):
            item = Gtk.MenuItem(label=name)
            item.connect("activate", lambda _i, n: (state.update(theme=n), save(f"theme {n}")), name)
            themes.append(item)
        theme.set_submenu(themes)
        menu.append(theme)
        view.set_submenu(menu)
        bar.append(view)
        return bar

    def on_density(self, _item, name):
        state["density"] = name
        save(f"density {name}")
        self.say(f"Density: {name}")

    def orders(self):
        page = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6, margin=8)
        self.store = Gtk.ListStore(int, str, str, str)
        for i in range(1, 61):
            self.store.append([i, NAMES[i % 10], f"{(i * 37) % 400 + 20}.00", "open"])
        self.view = Gtk.TreeView(model=self.store)
        for n, title in enumerate(("Order", "Customer", "Total", "Status")):
            self.view.append_column(Gtk.TreeViewColumn(title, Gtk.CellRendererText(), text=n))
        scroll = Gtk.ScrolledWindow()
        scroll.add(self.view)
        page.pack_start(scroll, True, True, 0)
        row = Gtk.Box(spacing=6)
        for label, handler in (("Open order", self.on_open), ("Cancel order", self.on_cancel)):
            b = Gtk.Button(label=label)
            b.connect("clicked", handler)
            row.pack_start(b, False, False, 0)
        archive = Gtk.Button(label="Archive all")
        archive.set_sensitive(False)
        archive.set_tooltip_text("Only a manager can archive")
        row.pack_start(archive, False, False, 0)
        printer = Gtk.Button(label="Print order", sensitive=False, tooltip_text="Select an order first")
        printer.connect("clicked", self.on_print)
        self.view.get_selection().connect("changed", lambda s: printer.set_sensitive(s.count_selected_rows() > 0))
        row.pack_start(printer, False, False, 0)
        page.pack_start(row, False, False, 0)
        return page

    def chosen(self):
        model, it = self.view.get_selection().get_selected()
        return (None, None) if it is None else (model, it)

    def on_open(self, _b):
        model, it = self.chosen()
        if it is None:
            return self.say("Select an order first")
        state["opened"] = model[it][0]
        save(f"open {model[it][0]}")
        self.say(f"Opened order {model[it][0]}")

    def on_print(self, _b):
        model, it = self.chosen()
        save(f"printed {model[it][0]}")
        self.say(f"Printed order {model[it][0]}")

    def on_cancel(self, _b):
        model, it = self.chosen()
        if it is None:
            return self.say("Select an order first")
        number = model[it][0]
        save(f"cancel asked {number}")
        d = Gtk.MessageDialog(transient_for=self, modal=True, message_type=Gtk.MessageType.QUESTION,
                              text=f"Cancel order {number}?")
        d.format_secondary_text("The customer will be told.")
        d.add_button("Keep order", Gtk.ResponseType.NO)
        d.add_button("Cancel order", Gtk.ResponseType.YES)
        answer = d.run()
        d.destroy()
        if answer == Gtk.ResponseType.YES:
            state["orders"][str(number)] = "cancelled"
            model[it][3] = "cancelled"
            save(f"cancelled {number}")
            self.say(f"Order {number} cancelled")
        else:
            save(f"kept {number}")
            self.say(f"Order {number} kept")

    def customer(self):
        grid = Gtk.Grid(column_spacing=8, row_spacing=8, margin=12)
        self.fields = {}
        for y, name in enumerate(("Name", "Email", "City")):
            label = Gtk.Label(label=name, xalign=0)
            entry = Gtk.Entry(hexpand=True)
            label.set_mnemonic_widget(entry)
            grid.attach(label, 0, y, 1, 1)
            grid.attach(entry, 1, y, 1, 1)
            self.fields[name.lower()] = entry
        label = Gtk.Label(label="Plan", xalign=0)
        self.plan = Gtk.ComboBoxText()
        for p in ("Free", "Team", "Business"):
            self.plan.append_text(p)
        self.plan.set_active(0)
        label.set_mnemonic_widget(self.plan)
        grid.attach(label, 0, 3, 1, 1)
        grid.attach(self.plan, 1, 3, 1, 1)
        self.news = Gtk.CheckButton(label="Send newsletter", active=True)
        grid.attach(self.news, 1, 4, 1, 1)
        create = Gtk.Button(label="Create customer")
        create.connect("clicked", self.on_create)
        grid.attach(create, 1, 5, 1, 1)
        return grid

    def on_create(self, _b):
        c = {k: e.get_text() for k, e in self.fields.items()}
        if "@" not in c["email"]:
            save("customer refused: email")
            return self.say("Email must contain @")
        c.update(plan=self.plan.get_active_text(), newsletter=self.news.get_active())
        state["customer"] = c
        save("customer created")
        self.say(f"Customer {c['name']} created")

    def shapes(self):
        # One picture rather than a drawn canvas: drawing needs a cairo binding that not every machine has.
        picture = GdkPixbuf.Pixbuf.new(GdkPixbuf.Colorspace.RGB, False, 8, 760, 480)
        picture.fill(0xFFFFFFFF)
        for _name, x, y, rgb in self.SHAPES:
            picture.new_subpixbuf(x - 30, y - 30, 60, 60).fill(rgb)
        area = Gtk.EventBox(halign=Gtk.Align.START, valign=Gtk.Align.START)
        area.add(Gtk.Image.new_from_pixbuf(picture))
        area.connect("button-press-event", self.on_shape)
        return area

    SHAPES = [("blue square", 120, 120, 0x1A4DE6FF), ("green square", 420, 300, 0x1A9933FF),
              ("red square", 650, 160, 0xD91A1AFF), ("yellow square", 220, 380, 0xF2CC1AFF)]

    def on_shape(self, _w, event):
        hit = next((n for n, x, y, _ in self.SHAPES if abs(event.x - x) <= 30 and abs(event.y - y) <= 30), "nothing")
        state["shape"] = hit
        save(f"clicked {hit}")
        self.say(f"Clicked {hit}")


App().show_all()
Gtk.main()
