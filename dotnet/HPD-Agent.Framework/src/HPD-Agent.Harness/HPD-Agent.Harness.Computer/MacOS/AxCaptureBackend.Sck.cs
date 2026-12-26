using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

/// <summary>
/// ScreenCaptureKit (spec route <c>mac_sck</c>, the first macOS rung): SCShareableContent finds the window by its
/// window-server number, an SCContentFilter for that window alone, and SCScreenshotManager (macOS 14+) returns one
/// CGImage, drawn into BGRA bytes. A covered window is captured as itself. Needs Screen Recording, like every rung.
/// </summary>
internal sealed partial class AxCaptureBackend
{
    private static readonly TimeSpan SckTimeout = TimeSpan.FromSeconds(5); // spec mac_sck notes

    private static readonly bool SckAvailable = LoadSck();

    private static readonly bool Trace = System.Environment.GetEnvironmentVariable("HPD_SCK_TRACE") is not null;

    private static void Step(string what)
    {
        if (Trace) Console.Error.WriteLine("  sck: " + what);
    }

    private static bool LoadSck()
    {
        try
        {
            System.Runtime.InteropServices.NativeLibrary.Load("/System/Library/Frameworks/ScreenCaptureKit.framework/ScreenCaptureKit");
            return ObjC.Class("SCScreenshotManager") != 0 && ObjC.Class("SCShareableContent") != 0;
        }
        catch (DllNotFoundException) { return false; }
    }

    /// <summary>One frame of a window through ScreenCaptureKit, at the main display's backing scale.</summary>
    private static Evidence<RawFrame> Sck(uint windowNumber, Rect frame)
    {
        // A pool thread has no autorelease pool of its own: what the system hands out here would stay for the life of the process.
        var pool = ObjC.PoolPush();
        try { return SckFrame(windowNumber, frame); }
        finally { ObjC.PoolPop(pool); }
    }

    private static Evidence<RawFrame> SckFrame(uint windowNumber, Rect frame)
    {
        if (!SckAvailable) return Evidence<RawFrame>.Absent("ScreenCaptureKit's screenshot API needs macOS 14");
        Step("shareable content");
        using var content = new ObjC.Completion();
        ObjC.Send(ObjC.Class("SCShareableContent"), "getShareableContentWithCompletionHandler:", ObjC.ObjectErrorBlock(content));
        if (!content.Wait(SckTimeout)) return Evidence<RawFrame>.Unknown("SCShareableContent did not answer within 5 s");
        if (content.Result == 0) return Evidence<RawFrame>.Unknown($"SCShareableContent: {ObjC.Describe(content.Error)}");

        Step("windows");
        var windows = ObjC.Send(content.Result, "windows");
        nint window = 0;
        var n = ObjC.SendNUIntResult(windows, "count");
        for (nuint i = 0; i < n && window == 0; i++)
        {
            var w = ObjC.Send(windows, "objectAtIndex:", (nint)i);
            if (ObjC.SendUInt32(w, "windowID") == windowNumber) window = w;
        }
        if (window == 0) return Evidence<RawFrame>.Absent($"window {windowNumber} is not in ScreenCaptureKit's shareable content");

        Step("filter and configuration");
        var main = CG.CGMainDisplayID();
        var scale = Math.Max(1.0, CG.CGDisplayPixelsWide(main) / Math.Max(1.0, CG.CGDisplayBounds(main).Width));
        var filter = ObjC.Send(ObjC.Send(ObjC.Class("SCContentFilter"), "alloc"), "initWithDesktopIndependentWindow:", window);
        var config = ObjC.Send(ObjC.Send(ObjC.Class("SCStreamConfiguration"), "alloc"), "init");
        try
        {
            ObjC.SendNUInt(config, "setWidth:", (nuint)Math.Round(frame.Width * scale));
            ObjC.SendNUInt(config, "setHeight:", (nuint)Math.Round(frame.Height * scale));
            ObjC.SendBool(config, "setShowsCursor:", false);
            Step("screenshot");
            using var shot = new ObjC.Completion();
            ObjC.Send(ObjC.Class("SCScreenshotManager"), "captureImageWithFilter:configuration:completionHandler:", filter, config, ObjC.ObjectErrorBlock(shot));
            if (!shot.Wait(SckTimeout)) return Evidence<RawFrame>.Unknown("SCScreenshotManager did not answer within 5 s");
            if (shot.Result == 0) return Evidence<RawFrame>.Unknown($"SCScreenshotManager: {ObjC.Describe(shot.Error)}");
            Step("draw");
            return Draw(shot.Result);
        }
        finally
        {
            ObjC.Release(config);
            ObjC.Release(filter);
        }
    }

    /// <summary>A CGImage as BGRA bytes (premultiplied first, little endian: B, G, R, A in memory).</summary>
    private static unsafe Evidence<RawFrame> Draw(nint image)
    {
        int w = (int)CG.CGImageGetWidth(image), h = (int)CG.CGImageGetHeight(image);
        if (w <= 0 || h <= 0) return Evidence<RawFrame>.Unknown("an empty image");
        var bgra = new byte[w * h * 4];
        var space = CG.CGColorSpaceCreateDeviceRGB();
        try
        {
            fixed (byte* p = bgra)
            {
                var ctx = CG.CGBitmapContextCreate(p, (nuint)w, (nuint)h, 8, (nuint)(w * 4), space, CG.BitmapBgraPremultiplied);
                if (ctx == 0) return Evidence<RawFrame>.Unknown("CGBitmapContextCreate failed");
                try { CG.CGContextDrawImage(ctx, new CG.CGRect { X = 0, Y = 0, Width = w, Height = h }, image); }
                finally { CG.CGContextRelease(ctx); }
            }
        }
        finally { CG.CGColorSpaceRelease(space); }
        for (var i = 3; i < bgra.Length; i += 4) bgra[i] = 255;
        return Evidence<RawFrame>.Known(new RawFrame(w, h, bgra));
    }
}
