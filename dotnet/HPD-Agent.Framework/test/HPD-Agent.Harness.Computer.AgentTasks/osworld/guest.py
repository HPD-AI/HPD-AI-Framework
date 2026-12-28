"""Runs OSWorld's own guest server inside the task's desktop: guest.py <OSWorld checkout> <socket>

The desktop has no network, so the server listens on a Unix socket in the task's directory. What OSWorld's virtual
machine has set up is set up here: LibreOffice and the browser start without their first-run windows, and LibreOffice saves
Office files without asking whether to keep their format (OSWorld's checks save with Ctrl+S alone).
"""
import os
import subprocess
import sys

checkout, socket_path = sys.argv[1:]
home = os.environ["HOME"]
# The display lets everyone in, but the X library prints a warning, into what OSWorld reads, when no entry is there for it.
subprocess.run(["xauth", "-f", os.path.join(home, ".Xauthority"), "add", os.environ["DISPLAY"], ".", "00" * 16], check=True)

SETTINGS = [
    ("/org.openoffice.Office.Common/Misc", "FirstRun", "false"),
    ("/org.openoffice.Office.Common/Misc", "ShowTipOfTheDay", "false"),
    ("/org.openoffice.Office.Common/Save/Document", "WarnAlienFormat", "false"),
    ("/org.openoffice.Setup/Product", "ooSetupLastVersion", "99.9"),
    ("/org.openoffice.Setup/Office", "LastCompatibilityCheckID", ""),
]
profile = os.path.join(home, ".config/libreoffice/4/user")
os.makedirs(profile, exist_ok=True)
with open(os.path.join(profile, "registrymodifications.xcu"), "w") as f:
    f.write('<?xml version="1.0" encoding="UTF-8"?>\n<oor:items xmlns:oor="http://openoffice.org/2001/registry" '
            'xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">\n')
    for path, name, value in SETTINGS:
        f.write(f'<item oor:path="{path}"><prop oor:name="{name}" oor:op="fuse"><value>{value}</value></prop></item>\n')
    f.write("</oor:items>\n")

with open(os.path.join(home, ".config/mimeapps.list"), "w") as f:
    f.write("[Default Applications]\napplication/pdf=org.gnome.Evince.desktop\n")  # otherwise GIMP

# OSWorld reads the browser's settings where Google Chrome keeps them. Another build of it has its own directory's name.
os.makedirs(os.path.join(home, ".config/google-chrome"), exist_ok=True)
open(os.path.join(home, ".config/google-chrome", "First Run"), "a").close()  # there the browser was used before: no welcome pages
for name in ("google-chrome-for-testing", "chromium"):
    if not os.path.lexists(os.path.join(home, ".config", name)):
        os.symlink("google-chrome", os.path.join(home, ".config", name))

sys.path.insert(0, os.path.join(checkout, "desktop_env", "server"))
from main import app  # noqa: E402

app.run(host="unix://" + socket_path, threaded=True, use_reloader=False)
