// An AppKit window whose scroll areas say where they stand ("Said: ..."), used through the tools as an agent would.
import AppKit

final class Lines: NSObject, NSTableViewDataSource, NSTableViewDelegate {
    func numberOfRows(in tableView: NSTableView) -> Int { 100 }
    func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? { NSTextField(labelWithString: "Entry \(row + 1)") }
}

final class Chosen: NSObject {
    @objc func changed(_ note: Notification) {
        guard let table = note.object as? NSTableView else { return }
        said.stringValue = "Said: chosen " + table.selectedRowIndexes.map { String($0 + 1) }.joined(separator: ",")
    }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let window = NSWindow(contentRect: NSRect(x: 120, y: 120, width: 460, height: 420), styleMask: [.titled, .closable], backing: .buffered, defer: false)
window.title = "Scroll fixture"
let said = NSTextField(labelWithString: "Said: nothing")
let stack = NSStackView()
stack.orientation = .vertical
stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
stack.addArrangedSubview(said)

func area(_ document: NSView, _ what: String, height: CGFloat) {
    let scroll = NSScrollView()
    scroll.documentView = document
    scroll.hasVerticalScroller = true
    scroll.hasHorizontalScroller = true
    scroll.translatesAutoresizingMaskIntoConstraints = false
    scroll.widthAnchor.constraint(equalToConstant: 420).isActive = true
    scroll.heightAnchor.constraint(equalToConstant: height).isActive = true
    scroll.contentView.postsBoundsChangedNotifications = true
    NotificationCenter.default.addObserver(forName: NSView.boundsDidChangeNotification, object: scroll.contentView, queue: .main) { _ in
        let at = scroll.contentView.bounds.origin
        said.stringValue = "Said: \(what) at \(Int(at.x.rounded())),\(Int(at.y.rounded()))"
    }
    stack.addArrangedSubview(scroll)
}

// Lines that do not wrap and are longer than the view: else the text view takes the view's width and nothing scrolls sideways.
let terms = NSTextView(frame: NSRect(x: 0, y: 0, width: 420, height: 140))
let endless = NSSize(width: CGFloat.greatestFiniteMagnitude, height: CGFloat.greatestFiniteMagnitude)
terms.maxSize = endless
terms.isVerticallyResizable = true
terms.isHorizontallyResizable = true
terms.autoresizingMask = []
terms.textContainer?.widthTracksTextView = false
terms.textContainer?.containerSize = endless
terms.isEditable = false
terms.string = (1...80).map { "Clause \($0) of the terms, " + String(repeating: "which nobody reads to the end, ", count: 6) }.joined(separator: "\n")
terms.sizeToFit()
terms.setAccessibilityLabel("Terms")
area(terms, "terms", height: 140)

let lines = Lines()
let table = NSTableView()
let column = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("entry"))
column.width = 380
table.addTableColumn(column)
table.headerView = nil
table.dataSource = lines
table.delegate = lines
table.setAccessibilityLabel("Entries")
area(table, "entries", height: 140)
let chosen = Chosen()
NotificationCenter.default.addObserver(chosen, selector: #selector(Chosen.changed(_:)), name: NSTableView.selectionDidChangeNotification, object: table)

window.contentView = stack
window.makeKeyAndOrderFront(nil)
app.activate(ignoringOtherApps: true)
app.run()
