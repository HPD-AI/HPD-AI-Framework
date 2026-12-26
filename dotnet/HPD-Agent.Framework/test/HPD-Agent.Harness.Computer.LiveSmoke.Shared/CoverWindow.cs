using System.Diagnostics;
using System.Globalization;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>Another program's window that stays on top of everything, over a given rectangle: what a click must not land in.</summary>
internal static class CoverWindow
{
    public static Process Start(SmokeOs os, Rect over, string python = "python3")
    {
        static string N(double v) => ((int)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
        var (x, y, w, h) = (N(over.X), N(over.Y), N(over.Width), N(over.Height));
        return Process.Start(os switch
        {
            SmokeOs.Windows => new ProcessStartInfo("powershell", ["-NoProfile", "-Command",
                "Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; $f.Text = 'Cover'; $f.TopMost = $true; $f.ShowInTaskbar = $false; " +
                $"$f.FormBorderStyle = 'None'; $f.StartPosition = 'Manual'; $f.SetBounds({x}, {y}, {w}, {h}); [System.Windows.Forms.Application]::Run($f)"]),
            SmokeOs.MacOS => new ProcessStartInfo("osascript", ["-l", "JavaScript", "-e",
                "ObjC.import('Cocoa'); var a = $.NSApplication.sharedApplication; a.setActivationPolicy(1); var top = $.NSScreen.screens.objectAtIndex(0).frame.size.height; " +
                $"var w = $.NSPanel.alloc.initWithContentRectStyleMaskBackingDefer($.NSMakeRect({x}, top - {y} - {h}, {w}, {h}), 129, 2, false); " +
                "w.title = 'Cover'; w.level = 25; w.hidesOnDeactivate = false; w.orderFrontRegardless; $.NSRunLoop.currentRunLoop.run;"]), // not a.run: it makes this the app in front, which then does not give way
            _ => new ProcessStartInfo(python, ["-c",
                "import gi; gi.require_version('Gtk', '3.0'); from gi.repository import Gtk; w = Gtk.Window(type=Gtk.WindowType.POPUP, title='Cover'); " +
                $"w.set_default_size({w}, {h}); w.move({x}, {y}); w.show_all(); Gtk.main()"]),
        })!;
    }
}
