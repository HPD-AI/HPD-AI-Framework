// A control for the second-session spike: posts one key press and one click at the centre of the main display,
// to the HID tap or to the posting session's own tap, so the console sentinel's count can be read against it.
//   swiftc post_events.swift -o hpd-post-events && hpd-post-events hid|session
import ApplicationServices
import CoreGraphics
import Foundation

let tap: CGEventTapLocation = CommandLine.arguments.dropFirst().first == "session" ? .cgSessionEventTap : .cghidEventTap
let bounds = CGDisplayBounds(CGMainDisplayID())
let centre = CGPoint(x: bounds.midX, y: bounds.midY)
print("trusted: \(AXIsProcessTrusted()), posting to \(tap == .cghidEventTap ? "the HID tap" : "the session tap") at \(centre)")
for down in [true, false] {
    CGEvent(keyboardEventSource: nil, virtualKey: 0 /* a */, keyDown: down)?.post(tap: tap)
    usleep(20_000)
}
for type in [CGEventType.leftMouseDown, .leftMouseUp] {
    CGEvent(mouseEventSource: nil, mouseType: type, mouseCursorPosition: centre, mouseButton: .left)?.post(tap: tap)
    usleep(20_000)
}
usleep(500_000)
