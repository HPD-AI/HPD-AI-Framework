// The console's witness for the second-session spike. Runs in the GUI session that is on the console (the
// screen a user would be looking at), covers the main display with a frontmost window and a focused text field,
// and counts every keyboard and mouse event that reaches it, writing the count to the file it is given after
// each one. Input meant for the agent's background session must never land here: the spike expects 0.
//   swiftc console_sentinel.swift -o hpd-console-sentinel && hpd-console-sentinel <count file>
import AppKit

let countFile = CommandLine.arguments.count > 1 ? CommandLine.arguments[1] : "/tmp/hpd-console-sentinel.txt"
var events = 0
func record(_ what: String) {
    try? "\(events)\n\(what)\n".write(toFile: countFile, atomically: true, encoding: .utf8)
}

let app = NSApplication.shared
app.setActivationPolicy(.regular)
let frame = NSScreen.main?.frame ?? NSRect(x: 0, y: 0, width: 1024, height: 768)
let window = NSWindow(contentRect: frame, styleMask: [.borderless], backing: .buffered, defer: false)
window.title = "HPD console sentinel"
window.level = .screenSaver
let field = NSTextField(frame: NSRect(x: 40, y: frame.height / 2, width: frame.width - 80, height: 32))
window.contentView?.addSubview(field)
window.makeKeyAndOrderFront(nil)
window.makeFirstResponder(field)
app.activate(ignoringOtherApps: true)

NSEvent.addLocalMonitorForEvents(matching: [.keyDown, .keyUp, .leftMouseDown, .rightMouseDown, .otherMouseDown, .scrollWheel]) { event in
    events += 1
    record("\(event.type.rawValue) at \(event.locationInWindow)")
    return event
}
record("ready")
app.run()
