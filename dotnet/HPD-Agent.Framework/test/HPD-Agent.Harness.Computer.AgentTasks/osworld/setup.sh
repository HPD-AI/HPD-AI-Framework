#!/bin/sh
# Prepares a machine to run OSWorld tasks: setup.sh <directory>
# Makes <directory>/guest (what OSWorld's server needs inside the desktop) and <directory>/host (what its checks need),
# then: hpd-computer-agent-tasks --helper <helper> --osworld <OSWorld checkout> --osworld-python <directory> <task id>...
# Needs python3.12, and from the system: python3-pyatspi python3-tk python3-gi xdg-utils xauth wmctrl gnome-screenshot libgail-common gimp evince libreoffice.
set -eu
python3.12 -m venv --system-site-packages "$1/guest"
"$1/guest/bin/pip" install -q pyautogui pillow pynput requests flask numpy lxml pygame python3-xlib
python3.12 -m venv "$1/host"
"$1/host/bin/pip" install -q openpyxl pandas lxml cssselect rapidfuzz python-docx python-pptx pillow numpy requests \
  requests_toolbelt xmltodict tldextract borb==2.1.25 odfpy pypdf PyPDF2 pdfplumber pymupdf scikit-image scipy imagehash \
  opencv-python-headless formulas mutagen beautifulsoup4 playwright pydrive pytz pyyaml python-dotenv gymnasium \
  websocket-client fastdtw wrapt_timeout_decorator psutil pyacoustid
