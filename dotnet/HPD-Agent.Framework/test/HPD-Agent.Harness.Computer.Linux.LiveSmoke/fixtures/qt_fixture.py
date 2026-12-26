#!/usr/bin/env python3
"""Qt 6 fixture: the controls an agent meets in a Qt app; the status line says what reached each one."""
import os
import sys

os.environ.setdefault("QT_ACCESSIBILITY", "1")
os.environ.setdefault("QT_LINUX_ACCESSIBILITY_ALWAYS_ON", "1")

from PyQt6 import QtWidgets as W
from PyQt6.QtCore import Qt

app = W.QApplication(["qt-fixture"])
app.setApplicationName("qt-fixture")
win = W.QMainWindow()
win.setWindowTitle("Qt fixture")
box = W.QWidget()
rows = W.QVBoxLayout(box)
said = W.QLabel("Said: nothing")


def say(text):
    said.setText("Said: " + text)


def row(label, widget):
    line = W.QHBoxLayout()
    name = W.QLabel(label)
    name.setBuddy(widget)
    line.addWidget(name)
    line.addWidget(widget)
    rows.addLayout(line)
    return widget


rows.addWidget(said)
save = W.QPushButton("Save", clicked=lambda: say("saved"))
off = W.QPushButton("Unavailable", enabled=False)
flag = W.QCheckBox("Include drafts", toggled=lambda on: say(f"drafts {on}"))
small, large = W.QRadioButton("Small", checked=True), W.QRadioButton("Large")
large.toggled.connect(lambda on: on and say("size Large"))
for w in (save, off, flag, small, large):
    rows.addWidget(w)
city = row("City", W.QLineEdit())
city.editingFinished.connect(lambda: say("city " + city.text()))
fixed = row("Code", W.QLineEdit("A-1", readOnly=True))
region = row("Region", W.QComboBox())
region.addItems(["North", "South", "West"])
region.currentTextChanged.connect(lambda t: say("region " + t))
count = row("Count", W.QSpinBox(value=3))
count.valueChanged.connect(lambda n: say(f"count {n}"))
tabs = W.QTabWidget()
for name in ("Day", "Week"):
    tabs.addTab(W.QLabel(name + " view"), name)
tabs.currentChanged.connect(lambda i: say("tab " + tabs.tabText(i)))
rows.addWidget(tabs)
entries = W.QListWidget(accessibleName="Log")
entries.addItems([f"Entry {i}" for i in range(1, 61)])
entries.setFixedHeight(120)
entries.setVerticalScrollBarPolicy(Qt.ScrollBarPolicy.ScrollBarAlwaysOff)  # only the wheel moves it
entries.verticalScrollBar().valueChanged.connect(lambda v: say(f"log at {v}"))
rows.addWidget(entries)
table = W.QTableWidget(8, 2, accessibleName="Orders")
table.setSelectionBehavior(W.QAbstractItemView.SelectionBehavior.SelectRows)
for i in range(8):
    table.setItem(i, 0, W.QTableWidgetItem(f"Order {i + 1}"))
    table.setItem(i, 1, W.QTableWidgetItem("open"))
table.setFixedHeight(120)
table.itemSelectionChanged.connect(lambda: say("rows " + ",".join(str(r.row() + 1) for r in table.selectionModel().selectedRows())))
rows.addWidget(table)
area = W.QScrollArea(accessibleName="Terms")
text = W.QLabel("\n".join(f"Term {i}" for i in range(1, 81)))
area.setWidget(text)
area.setFixedHeight(120)
area.verticalScrollBar().valueChanged.connect(lambda v: say(f"terms at {v}"))
rows.addWidget(area)
menu = win.menuBar().addMenu("File")
menu.addAction("Open", lambda: say("opened"))
recent = menu.addMenu("Recent")
recent.addAction("Report.txt", lambda: say("opened Report.txt"))
win.setCentralWidget(box)
win.resize(420, 760)
win.show()
sys.exit(app.exec())
