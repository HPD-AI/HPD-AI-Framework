"""A GTK 3 window that is on the display seconds before its app is on the accessibility bus, as a slow start leaves it."""
import ctypes
import os

os.environ["NO_AT_BRIDGE"] = "1"
import gi

gi.require_version("Gtk", "3.0")
from gi.repository import GLib, Gtk

window = Gtk.Window(title="Late window")
window.set_default_size(300, 200)
button = Gtk.Button(label="Late button")
button.connect("clicked", lambda *_: button.set_label("Pressed"))
window.add(button)
window.show_all()


def join_the_bus():
    ctypes.CDLL(None).unsetenv(b"NO_AT_BRIDGE")
    ctypes.CDLL("libatk-bridge-2.0.so.0").atk_bridge_adaptor_init(None, None)


GLib.timeout_add(3000, join_the_bus)
Gtk.main()
