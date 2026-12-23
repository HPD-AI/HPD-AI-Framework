"""Runs OSWorld's own guest server inside the task's desktop: guest.py <OSWorld checkout> <socket>

The desktop has no network, so the server listens on a Unix socket in the task's directory. What OSWorld's virtual
machine has set up is set up here: LibreOffice starts without its first-run windows and saves Office files without asking
whether to keep their format (OSWorld's checks save with Ctrl+S alone).
"""
import os
import sys

checkout, socket_path = sys.argv[1:]
home = os.environ["HOME"]
open(os.path.join(home, ".Xauthority"), "a").close()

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

sys.path.insert(0, os.path.join(checkout, "desktop_env", "server"))
from main import app  # noqa: E402

app.run(host="unix://" + socket_path, threaded=True, use_reloader=False)
