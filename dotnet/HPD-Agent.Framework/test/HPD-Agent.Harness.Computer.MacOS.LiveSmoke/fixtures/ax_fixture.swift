// AppKit fixture for the macOS AX live smoke: one window of known controls with the
// control names of the GTK 3 and WinForms fixtures, so the three backends are checked
// against the same table. Build: swiftc ax_fixture.swift -o hpd-ax-fixture
import AppKit

// The menu the Act menu walk drives: Open and File > Recent > Report.txt say they ran in the status line.
let status = NSTextField(labelWithString: "Fixture status: ready")

final class Handler: NSObject {
    @objc func radio(_ sender: NSButton) {}
    @objc func open(_ sender: NSMenuItem) { status.stringValue = "Fixture status: opened" }
    @objc func report(_ sender: NSMenuItem) { status.stringValue = "Fixture status: opened Report.txt" }
}

final class Rows: NSObject, NSTableViewDataSource, NSTableViewDelegate {
    let rows = [("Row one", "1"), ("Row two", "2"), ("Row three", "3")]
    func numberOfRows(in tableView: NSTableView) -> Int { rows.count }
    func tableView(_ tableView: NSTableView, objectValueFor tableColumn: NSTableColumn?, row: Int) -> Any? {
        tableColumn?.identifier.rawValue == "name" ? rows[row].0 : rows[row].1
    }
}

func named<T: NSView>(_ view: T, _ name: String) -> T {
    view.setAccessibilityLabel(name)
    return view
}

func row(_ views: [NSView]) -> NSStackView {
    let r = NSStackView(views: views)
    r.orientation = .horizontal
    r.spacing = 8
    return r
}

func sized<T: NSView>(_ view: T, width: CGFloat, height: CGFloat? = nil) -> T {
    view.translatesAutoresizingMaskIntoConstraints = false
    view.widthAnchor.constraint(equalToConstant: width).isActive = true
    if let h = height { view.heightAnchor.constraint(equalToConstant: h).isActive = true }
    return view
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
// A File menu as the other fixtures have (File > Open, Autosave); AppKit's menu bar belongs to the application.
let mainMenu = NSMenu()
let appItem = NSMenuItem()
appItem.submenu = NSMenu(title: "hpd-ax-fixture")
mainMenu.addItem(appItem)
let fileItem = NSMenuItem()
let fileMenu = NSMenu(title: "File")
let handler = Handler()
let openItem = NSMenuItem(title: "Open", action: #selector(Handler.open(_:)), keyEquivalent: "")
openItem.target = handler
fileMenu.addItem(openItem)
let recentItem = NSMenuItem(title: "Recent", action: nil, keyEquivalent: "")
let recentMenu = NSMenu(title: "Recent")
let reportItem = NSMenuItem(title: "Report.txt", action: #selector(Handler.report(_:)), keyEquivalent: "")
reportItem.target = handler
recentMenu.addItem(reportItem)
recentItem.submenu = recentMenu
fileMenu.addItem(recentItem)
// No action: AppKit's menu validation shows it disabled.
fileMenu.addItem(NSMenuItem(title: "Disabled item", action: nil, keyEquivalent: ""))
let autosave = NSMenuItem(title: "Autosave", action: nil, keyEquivalent: "")
autosave.state = .on
fileMenu.addItem(autosave)
fileItem.submenu = fileMenu
mainMenu.addItem(fileItem)
app.mainMenu = mainMenu
let rows = Rows()

let window = NSWindow(contentRect: NSRect(x: 80, y: 80, width: 780, height: 720),
                      styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
window.title = "HPD A11y Fixture"

let stack = NSStackView()
stack.orientation = .vertical
stack.alignment = .leading
stack.spacing = 10
stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)

let button = NSButton(title: "Fixture button", target: nil, action: nil)
let toggle = NSButton(title: "Fixture toggle", target: nil, action: nil)
toggle.setButtonType(.pushOnPushOff)
toggle.state = .on
let checkbox = NSButton(checkboxWithTitle: "Fixture checkbox", target: nil, action: nil)
checkbox.state = .on
// Radio buttons with one superview and one action form a group.
let radioA = NSButton(radioButtonWithTitle: "Fixture radio A", target: handler, action: #selector(Handler.radio(_:)))
let radioB = NSButton(radioButtonWithTitle: "Fixture radio B", target: handler, action: #selector(Handler.radio(_:)))
radioB.state = .on
let toggleSwitch = named(NSSwitch(), "Fixture switch")
toggleSwitch.state = .on
stack.addArrangedSubview(row([button, toggle, checkbox, radioA, radioB, toggleSwitch]))

let entry = sized(named(NSTextField(string: "hello"), "Fixture entry"), width: 160)
let secret = sized(named(NSSecureTextField(string: "s3cret"), "Fixture password"), width: 160)
let combo = named(NSPopUpButton(frame: .zero, pullsDown: false), "Fixture combo")
combo.addItems(withTitles: ["Alpha", "Beta", "Gamma"])
combo.selectItem(at: 1)
let spin = named(NSStepper(), "Fixture spin")
spin.minValue = 0
spin.maxValue = 10
spin.increment = 1
stack.addArrangedSubview(row([entry, secret, combo, spin]))

let slider = sized(named(NSSlider(value: 40, minValue: 0, maxValue: 100, target: nil, action: nil), "Fixture slider"), width: 300)
let progress = sized(named(NSProgressIndicator(), "Fixture progress"), width: 200)
progress.isIndeterminate = false
progress.minValue = 0
progress.maxValue = 100
progress.doubleValue = 60
stack.addArrangedSubview(row([slider, progress]))

let expander = named(NSButton(title: "", target: nil, action: nil), "Fixture expander")
expander.bezelStyle = .disclosure
expander.setButtonType(.pushOnPushOff)
expander.state = .off
stack.addArrangedSubview(expander)

let table = NSTableView()
for (id, title) in [("name", "Name"), ("value", "Value")] {
    let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier(id))
    column.title = title
    column.width = 140
    table.addTableColumn(column)
}
table.dataSource = rows
table.delegate = rows
_ = named(table, "Fixture table")
let scroll = sized(NSScrollView(), width: 320, height: 110)
scroll.documentView = table
scroll.hasVerticalScroller = true
stack.addArrangedSubview(scroll)

let tabs = sized(named(NSTabView(), "Fixture tabs"), width: 280, height: 100)
let one = NSTabViewItem(identifier: "one")
one.label = "Tab one"
one.view = NSTextField(labelWithString: "First page")
let two = NSTabViewItem(identifier: "two")
two.label = "Tab two"
two.view = NSTextField(labelWithString: "Second page")
tabs.addTabViewItem(one)
tabs.addTabViewItem(two)
stack.addArrangedSubview(tabs)

// No accessibility label: a label's text is its own name (AXValue), as in real apps.
stack.addArrangedSubview(NSTextField(labelWithString: "Fixture static text"))
stack.addArrangedSubview(status)

// Look-alikes: a Remove button per item, all named the same. Removing one shifts the others into its place.
final class Remover: NSObject {
    let item: String, label: NSTextField
    init(_ item: String, _ label: NSTextField) { self.item = item; self.label = label }
    @objc func remove(_ sender: NSButton) {
        label.removeFromSuperview()
        sender.removeFromSuperview()
        status.stringValue = "Fixture status: removed \(item)"
    }
}
var removers: [Remover] = []
let items = row([])
for item in ["Item one", "Item two", "Item three"] {
    let label = NSTextField(labelWithString: item)
    let remover = Remover(item, label)
    removers.append(remover)
    items.addArrangedSubview(label)
    items.addArrangedSubview(NSButton(title: "Remove", target: remover, action: #selector(Remover.remove(_:))))
}
stack.addArrangedSubview(items)

window.contentView = stack
window.makeKeyAndOrderFront(nil)
// When AppKit starts and ends tracking a menu: while it does, a press is the menu's.
for (name, what) in [(NSMenu.didBeginTrackingNotification, "begins"), (NSMenu.didEndTrackingNotification, "ends")] {
    NotificationCenter.default.addObserver(forName: name, object: nil, queue: nil) { note in
        FileHandle.standardError.write("  fixture: tracking \(what) \((note.object as? NSMenu)?.title ?? "?")\n".data(using: .utf8)!)
    }
}
// The mouse presses this app is given, for a click that does not land: where, on what, and whether the window could take it.
NSEvent.addLocalMonitorForEvents(matching: [.leftMouseDown, .leftMouseUp]) { event in
    let hit = event.window?.contentView?.superview?.hitTest(event.locationInWindow)
    FileHandle.standardError.write("  fixture: \(event.type == .leftMouseDown ? "down" : "up") #\(event.clickCount) at \(event.locationInWindow) on \(hit.map { String(describing: type(of: $0)) } ?? "nothing") key=\(event.window?.isKeyWindow ?? false) active=\(NSApp.isActive)\n".data(using: .utf8)!)
    return event
}
app.activate(ignoringOtherApps: true)
app.run()
