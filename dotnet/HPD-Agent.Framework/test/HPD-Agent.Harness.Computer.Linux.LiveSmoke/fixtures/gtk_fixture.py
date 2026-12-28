#!/usr/bin/env python3
"""GTK 3 fixture: one window of known controls for the accessibility probe.

Every control has a stable accessible name, so a dump can be checked against
the vocabulary ("Fixture checkbox" must map to role checkbox, state checked).
Run under a session bus with accessibility on; it stays open until killed.
"""
import gi

gi.require_version("Gtk", "3.0")
from gi.repository import Gtk  # noqa: E402


def named(widget, name):
    widget.get_accessible().set_name(name)
    return widget


def build():
    win = Gtk.Window(title="HPD A11y Fixture")
    win.set_default_size(640, 520)
    win.connect("destroy", Gtk.main_quit)
    box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6, margin=8)
    win.add(box)

    # The menu the Act menu walk drives: Open and File > Recent > Report.txt say they ran in the status line.
    status = Gtk.Label(label="Fixture status: ready")
    menubar = Gtk.MenuBar()
    file_item = Gtk.MenuItem(label="File")
    menu = Gtk.Menu()
    open_item = Gtk.MenuItem(label="Open")
    open_item.connect("activate", lambda *_: status.set_text("Fixture status: opened"))
    menu.append(open_item)
    recent = Gtk.MenuItem(label="Recent")
    recent_menu = Gtk.Menu()
    report = Gtk.MenuItem(label="Report.txt")
    report.connect("activate", lambda *_: status.set_text("Fixture status: opened Report.txt"))
    recent_menu.append(report)
    recent.set_submenu(recent_menu)
    menu.append(recent)
    disabled = Gtk.MenuItem(label="Disabled item")
    disabled.set_sensitive(False)
    menu.append(disabled)
    menu.append(Gtk.CheckMenuItem(label="Autosave", active=True))
    file_item.set_submenu(menu)
    menubar.append(file_item)
    box.pack_start(menubar, False, False, 0)

    row = Gtk.Box(spacing=6)
    row.pack_start(named(Gtk.Button(label="Fixture button"), "Fixture button"), False, False, 0)
    row.pack_start(named(Gtk.ToggleButton(label="Fixture toggle", active=True), "Fixture toggle"), False, False, 0)
    row.pack_start(named(Gtk.CheckButton(label="Fixture checkbox", active=True), "Fixture checkbox"), False, False, 0)
    radio_a = named(Gtk.RadioButton(label="Fixture radio A"), "Fixture radio A")
    radio_b = named(Gtk.RadioButton.new_with_label_from_widget(radio_a, "Fixture radio B"), "Fixture radio B")
    radio_b.set_active(True)
    row.pack_start(radio_a, False, False, 0)
    row.pack_start(radio_b, False, False, 0)
    row.pack_start(named(Gtk.Switch(active=True), "Fixture switch"), False, False, 0)
    box.pack_start(row, False, False, 0)

    row2 = Gtk.Box(spacing=6)
    row2.pack_start(named(Gtk.Entry(text="hello"), "Fixture entry"), True, True, 0)
    secret = named(Gtk.Entry(text="s3cret"), "Fixture password")
    secret.set_visibility(False)
    row2.pack_start(secret, True, True, 0)
    combo = Gtk.ComboBoxText()
    for item in ("Alpha", "Beta", "Gamma"):
        combo.append_text(item)
    combo.set_active(1)
    row2.pack_start(named(combo, "Fixture combo"), False, False, 0)
    row2.pack_start(named(Gtk.SpinButton.new_with_range(0, 10, 1), "Fixture spin"), False, False, 0)
    box.pack_start(row2, False, False, 0)

    scale = Gtk.Scale.new_with_range(Gtk.Orientation.HORIZONTAL, 0, 100, 1)
    scale.set_value(40)
    box.pack_start(named(scale, "Fixture slider"), False, False, 0)
    progress = Gtk.ProgressBar(fraction=0.6)
    box.pack_start(named(progress, "Fixture progress"), False, False, 0)
    box.pack_start(named(Gtk.LinkButton(uri="https://example.invalid", label="Fixture link"), "Fixture link"), False, False, 0)

    expander = Gtk.Expander(label="Fixture expander", expanded=False)
    expander.add(Gtk.Label(label="Hidden detail"))
    box.pack_start(named(expander, "Fixture expander"), False, False, 0)

    store = Gtk.ListStore(str, str)
    for r in (("Row one", "1"), ("Row two", "2"), ("Row three", "3")):
        store.append(r)
    tree = Gtk.TreeView(model=store)
    for i, title in enumerate(("Name", "Value")):
        tree.append_column(Gtk.TreeViewColumn(title, Gtk.CellRendererText(), text=i))
    box.pack_start(named(tree, "Fixture table"), True, True, 0)

    notebook = Gtk.Notebook()
    notebook.append_page(Gtk.Label(label="First page"), Gtk.Label(label="Tab one"))
    notebook.append_page(Gtk.Label(label="Second page"), Gtk.Label(label="Tab two"))
    box.pack_start(named(notebook, "Fixture tabs"), False, False, 0)

    box.pack_start(Gtk.Label(label="Fixture static text"), False, False, 0)
    box.pack_start(status, False, False, 0)
    # Look-alikes: a Remove button per item, all named the same. Removing one shifts the others into its place.
    items = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
    for item in ("Item one", "Item two", "Item three"):
        label = Gtk.Label(label=item)
        remove = Gtk.Button(label="Remove")

        def removed(button, item=item, label=label):
            label.destroy()
            button.destroy()
            status.set_text(f"Fixture status: removed {item}")

        remove.connect("clicked", removed)
        items.pack_start(label, False, False, 0)
        items.pack_start(remove, False, False, 0)
    box.pack_start(items, False, False, 0)
    win.show_all()
    return win


if __name__ == "__main__":
    build()
    Gtk.main()
