// An AppKit window that says what reached it ("Said: ..."), used through the tools as an agent would. With a keyboard layout's
// id as its argument it types on that layout, and puts the one in use back when it ends.
import AppKit
import Carbon

let said = NSTextField(labelWithString: "Said: ready")
func say(_ what: String) { said.stringValue = "Said: " + what }

func layout(_ id: String) -> TISInputSource? {
    let wanted = [kTISPropertyInputSourceID as String: id] as CFDictionary
    return (TISCreateInputSourceList(wanted, true)?.takeRetainedValue() as? [TISInputSource])?.first
}

final class Shortcuts: NSObject {
    @objc func pressed(_ item: NSMenuItem) { say("shortcut " + item.keyEquivalent) }
}

final class Notes: NSObject, NSTextViewDelegate {
    func textDidChange(_ note: Notification) {
        guard let view = note.object as? NSTextView else { return }
        say("notes heard \(view.string.count), undo \(view.undoManager?.canUndo ?? false)")
    }
}

final class Pad: NSView {
    func held(_ event: NSEvent) -> String {
        let flags = event.modifierFlags.intersection([.command, .shift, .option, .control])
        return flags.isEmpty ? "plain" : flags == .option ? "alt" : flags == .shift ? "shift" : flags == .command ? "cmd" : "other"
    }
    override func acceptsFirstMouse(for event: NSEvent?) -> Bool { true }
    override func mouseDown(with event: NSEvent) {}
    override func mouseUp(with event: NSEvent) { say("released " + held(event)) }
    override func scrollWheel(with event: NSEvent) { say("wheel " + held(event)) }
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)

let shortcuts = Shortcuts()
let bar = NSMenu()
let first = NSMenuItem()
first.submenu = NSMenu(title: "Acts")
bar.addItem(first)
let holder = NSMenuItem(title: "Keys", action: nil, keyEquivalent: "")
let keys = NSMenu(title: "Keys")
for key in ["a", "q", "z", "w", "m", ",", "1"] {
    let item = NSMenuItem(title: "Key \(key)", action: #selector(Shortcuts.pressed(_:)), keyEquivalent: key)
    item.target = shortcuts
    keys.addItem(item)
}
holder.submenu = keys
bar.addItem(holder)
app.mainMenu = bar

let window = NSWindow(contentRect: NSRect(x: 140, y: 100, width: 460, height: 460), styleMask: [.titled, .closable, .miniaturizable], backing: .buffered, defer: false)
window.title = "Acts fixture"
let stack = NSStackView()
stack.orientation = .vertical
stack.alignment = .leading
stack.edgeInsets = NSEdgeInsets(top: 12, left: 12, bottom: 12, right: 12)
stack.addArrangedSubview(said)

let scroll = NSScrollView()
let text = NSTextView(frame: NSRect(x: 0, y: 0, width: 420, height: 110))
text.allowsUndo = true
text.isRichText = false
text.setAccessibilityLabel("Notes")
let notes = Notes()
text.delegate = notes
scroll.documentView = text
scroll.widthAnchor.constraint(equalToConstant: 420).isActive = true
scroll.heightAnchor.constraint(equalToConstant: 110).isActive = true
stack.addArrangedSubview(scroll)

let file = NSTextField(string: "report.txt")
file.setAccessibilityLabel("Name")
file.setAccessibilityFilename("report.txt")
stack.addArrangedSubview(file)

let pad = Pad()
pad.wantsLayer = true
pad.layer?.backgroundColor = NSColor.systemTeal.cgColor
pad.setAccessibilityElement(true)
pad.setAccessibilityRole(.group)
pad.setAccessibilityLabel("Pad")
pad.widthAnchor.constraint(equalToConstant: 300).isActive = true
pad.heightAnchor.constraint(equalToConstant: 130).isActive = true
stack.addArrangedSubview(pad)

let before = TISCopyCurrentKeyboardLayoutInputSource()?.takeRetainedValue()
if CommandLine.arguments.count > 1 {
    if let wanted = layout(CommandLine.arguments[1]) {
        let enabled = TISEnableInputSource(wanted), selected = TISSelectInputSource(wanted)
        say(enabled == noErr && selected == noErr ? "ready on \(CommandLine.arguments[1])" : "layout refused \(enabled) \(selected)")
    } else { say("no such layout") }
}
signal(SIGTERM, SIG_IGN)
let ending = DispatchSource.makeSignalSource(signal: SIGTERM, queue: .main)
ending.setEventHandler { if let before { TISSelectInputSource(before) }; exit(0) }
ending.resume()

// In the run's log only: which key arrived, for a shortcut that is not taken.
NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
    print("  fixture: key \(event.keyCode) \"\(event.charactersIgnoringModifiers ?? "")\" flags \(event.modifierFlags.intersection(.deviceIndependentFlagsMask).rawValue)")
    fflush(stdout)
    return event
}

window.contentView = stack
window.makeKeyAndOrderFront(nil)
window.makeFirstResponder(text)
app.activate(ignoringOtherApps: true)
app.run()
