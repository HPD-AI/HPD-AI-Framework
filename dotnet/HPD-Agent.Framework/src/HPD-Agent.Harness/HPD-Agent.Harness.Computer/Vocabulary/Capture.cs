using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>A captured frame: 32-bit pixels (B, G, R, A in memory), row-major, no padding.</summary>
public sealed record RawFrame(int Width, int Height, byte[] Bgra)
{
    /// <summary>The smallest box with every pixel that differs from an earlier frame; null when none does, all of it when the sizes differ.</summary>
    internal (int X0, int Y0, int X1, int Y1)? Changed(RawFrame before)
    {
        if (before.Width != Width || before.Height != Height) return (0, 0, Width, Height);
        int x0 = Width, x1 = 0, y0 = -1, y1 = 0;
        for (var y = 0; y < Height; y++)
        {
            ReadOnlySpan<uint> now = Row(y), then = before.Row(y);
            var same = now.CommonPrefixLength(then);
            if (same == Width) continue;
            x0 = Math.Min(x0, same);
            for (same = Width; now[same - 1] == then[same - 1];) same--;
            x1 = Math.Max(x1, same);
            if (y0 < 0) y0 = y;
            y1 = y + 1;
        }
        return y0 < 0 ? null : (x0, y0, x1, y1);
    }

    private ReadOnlySpan<uint> Row(int y) => MemoryMarshal.Cast<byte, uint>(Bgra.AsSpan(y * Width * 4, Width * 4));
}

/// <summary>
/// The OS-independent part of capture (spec physical <c>capture</c> and <c>coordinates</c>): stillness sampling,
/// the black-frame check, scaling to the model image, PNG encoding, and the ledger that binds each capture id to
/// its transform so coordinate input can be mapped (and refused when it falls outside).
/// </summary>
public static class CaptureCore
{
    /// <summary>The model image fits inside this, never enlarged (spec coordinates.spaces.model_image).</summary>
    public const int ModelWidth = 1366, ModelHeight = 768;

    /// <summary>Stillness: sample every 100 ms; quiet = at least 4 identical samples spanning at least 300 ms; give up at 3000 ms (spec timing.stillness).</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100), MinSpan = TimeSpan.FromMilliseconds(300), MaxSettle = TimeSpan.FromMilliseconds(3000);

    public const int MinSamples = 4;

    /// <summary>A text caret fits in this, on a screen of high density too.</summary>
    private const int CaretWidth = 32, CaretHeight = 64;

    /// <summary>
    /// Samples frames until they hold still or <paramref name="settle"/> (at most 3000 ms) passes; the last frame and whether it
    /// was quiet. A caret that fades in and out never holds still: when for as long as stillness takes nothing changed but one
    /// spot of a caret's size, and that more than once, waiting longer brings nothing. The frame is then not quiet.
    /// </summary>
    public static async ValueTask<Evidence<(RawFrame Frame, bool Quiescent)>> SettleAsync(Func<Evidence<RawFrame>> grab, TimeSpan settle, Deadline deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(grab);
        var until = DateTime.UtcNow + (settle > MaxSettle ? MaxSettle : settle);
        var first = grab();
        if (!first.IsKnown) return Fail<(RawFrame, bool)>(first);
        var frame = first.Value!;
        var same = 1;
        var since = DateTime.UtcNow;
        (int X0, int Y0, int X1, int Y1) spot = (int.MaxValue, int.MaxValue, 0, 0);
        var (blinks, samples, calm) = (0, 1, since);
        while (true)
        {
            var now = DateTime.UtcNow;
            if (same >= MinSamples && now - since >= MinSpan) return Evidence<(RawFrame, bool)>.Known((frame, true));
            if (now >= until || deadline.Expired || settle <= TimeSpan.Zero) return Evidence<(RawFrame, bool)>.Known((frame, settle <= TimeSpan.Zero ? false : same >= MinSamples));
            if (blinks > 1 && samples >= MinSamples && now - calm >= MinSpan) return Evidence<(RawFrame, bool)>.Known((frame, false));
            await Task.Delay(Poll, ct).ConfigureAwait(false);
            var next = grab();
            if (!next.IsKnown) return Fail<(RawFrame, bool)>(next);
            samples++;
            if (next.Value!.Changed(frame) is not { } box) same++;
            else
            {
                same = 1;
                since = DateTime.UtcNow;
                spot = (Math.Min(spot.X0, box.X0), Math.Min(spot.Y0, box.Y0), Math.Max(spot.X1, box.X1), Math.Max(spot.Y1, box.Y1));
                blinks++;
                if (spot.X1 - spot.X0 > CaretWidth || spot.Y1 - spot.Y0 > CaretHeight)
                    (spot, blinks, samples, calm) = ((int.MaxValue, int.MaxValue, 0, 0), 0, 1, since);
            }
            frame = next.Value;
        }
    }

    /// <summary>A uniformly black frame is a failure, not an image (spec capture.rules: a 16x16 grid with every channel at most 3).</summary>
    public static bool IsBlack(RawFrame f)
    {
        ArgumentNullException.ThrowIfNull(f);
        if (f.Width == 0 || f.Height == 0) return true;
        for (var gy = 0; gy < 16; gy++)
            for (var gx = 0; gx < 16; gx++)
            {
                var x = (int)((gx + 0.5) * f.Width / 16);
                var y = (int)((gy + 0.5) * f.Height / 16);
                var i = (y * f.Width + x) * 4;
                if (f.Bgra[i] > 3 || f.Bgra[i + 1] > 3 || f.Bgra[i + 2] > 3) return false;
            }
        return true;
    }

    /// <summary>The frame scaled (box filter) to fit the model image, never enlarged.</summary>
    public static RawFrame FitModel(RawFrame f)
    {
        ArgumentNullException.ThrowIfNull(f);
        var scale = Math.Min(1.0, Math.Min((double)ModelWidth / f.Width, (double)ModelHeight / f.Height));
        if (scale >= 1.0) return f;
        return Resize(f, Math.Max(1, (int)Math.Round(f.Width * scale)), Math.Max(1, (int)Math.Round(f.Height * scale)));
    }

    /// <summary>The frame scaled down to w x h with a box filter.</summary>
    public static RawFrame Resize(RawFrame f, int w, int h)
    {
        ArgumentNullException.ThrowIfNull(f);
        var dst = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var y0 = y * f.Height / h;
            var y1 = Math.Max(y0 + 1, (y + 1) * f.Height / h);
            for (var x = 0; x < w; x++)
            {
                var x0 = x * f.Width / w;
                var x1 = Math.Max(x0 + 1, (x + 1) * f.Width / w);
                long b = 0, g = 0, r = 0, a = 0, n = 0;
                for (var sy = y0; sy < y1; sy++)
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var i = (sy * f.Width + sx) * 4;
                        b += f.Bgra[i]; g += f.Bgra[i + 1]; r += f.Bgra[i + 2]; a += f.Bgra[i + 3]; n++;
                    }
                var o = (y * w + x) * 4;
                dst[o] = (byte)(b / n); dst[o + 1] = (byte)(g / n); dst[o + 2] = (byte)(r / n); dst[o + 3] = (byte)(a / n);
            }
        }
        return new RawFrame(w, h, dst);
    }

    /// <summary>PNG (8-bit RGB, zlib from the BCL: no native dependency, AOT-safe).</summary>
    public static byte[] Png(RawFrame f)
    {
        ArgumentNullException.ThrowIfNull(f);
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Fastest, leaveOpen: true))
        {
            var row = new byte[1 + f.Width * 3];
            for (var y = 0; y < f.Height; y++)
            {
                row[0] = 0; // filter: none
                for (var x = 0; x < f.Width; x++)
                {
                    var i = (y * f.Width + x) * 4;
                    row[1 + x * 3] = f.Bgra[i + 2]; row[2 + x * 3] = f.Bgra[i + 1]; row[3 + x * 3] = f.Bgra[i];
                }
                z.Write(row);
            }
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, f.Width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), f.Height);
        ihdr[8] = 8; ihdr[9] = 2; // bit depth 8, colour type RGB
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", raw.ToArray());
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>
    /// Decodes an 8-bit, non-interlaced RGB or RGBA PNG (what screencapture writes) to a frame; anything else is
    /// Unknown. Used where an OS tool hands back an encoded image, so it goes through the same pipeline.
    /// </summary>
    public static Evidence<RawFrame> DecodePng(ReadOnlySpan<byte> png)
    {
        if (png.Length < 33 || !png[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return Evidence<RawFrame>.Unknown("not a PNG");
        int w = 0, h = 0, channels = 0;
        using var idat = new MemoryStream();
        var at = 8;
        while (at + 8 <= png.Length)
        {
            var len = BinaryPrimitives.ReadInt32BigEndian(png[at..]);
            var type = System.Text.Encoding.ASCII.GetString(png.Slice(at + 4, 4));
            if (len < 0 || at + 12 + len > png.Length) return Evidence<RawFrame>.Unknown("truncated PNG");
            var data = png.Slice(at + 8, len);
            if (type == "IHDR")
            {
                w = BinaryPrimitives.ReadInt32BigEndian(data);
                h = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                if (data[8] != 8 || data[12] != 0 || data[9] is not (2 or 6)) return Evidence<RawFrame>.Unknown($"unsupported PNG (depth {data[8]}, colour {data[9]}, interlace {data[12]})");
                channels = data[9] == 6 ? 4 : 3;
            }
            else if (type == "IDAT") idat.Write(data);
            else if (type == "IEND") break;
            at += 12 + len;
        }
        if (w <= 0 || h <= 0) return Evidence<RawFrame>.Unknown("PNG without IHDR");
        idat.Position = 0;
        using var z = new ZLibStream(idat, CompressionMode.Decompress);
        var stride = w * channels;
        var prev = new byte[stride];
        var cur = new byte[stride];
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var filter = z.ReadByte();
            if (filter < 0) return Evidence<RawFrame>.Unknown("truncated image data");
            z.ReadExactly(cur);
            for (var i = 0; i < stride; i++)
            {
                int a = i >= channels ? cur[i - channels] : 0, b = prev[i], c = i >= channels ? prev[i - channels] : 0;
                cur[i] = (byte)(cur[i] + filter switch
                {
                    1 => a,
                    2 => b,
                    3 => (a + b) / 2,
                    4 => Paeth(a, b, c),
                    _ => 0,
                });
            }
            for (var x = 0; x < w; x++)
            {
                var o = (y * w + x) * 4;
                var s = x * channels;
                bgra[o] = cur[s + 2]; bgra[o + 1] = cur[s + 1]; bgra[o + 2] = cur[s]; bgra[o + 3] = channels == 4 ? cur[s + 3] : (byte)255;
            }
            (prev, cur) = (cur, prev);
        }
        return Evidence<RawFrame>.Known(new RawFrame(w, h, bgra));
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        s.Write(len);
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = ~Crc(Crc(0xFFFFFFFFu, t), data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        s.Write(len);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// <summary>The PNG chunk CRC-32 (ISO 3309), running over <paramref name="data"/>.</summary>
    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    /// <summary>
    /// Builds the capture from a settled native frame whose pixels cover <paramref name="nativeBounds"/> (input
    /// coordinates: desktop pixels, or macOS points), registering its transform in <paramref name="ledger"/>.
    /// </summary>
    /// <param name="windowRect">The window's rectangle as the input backend reads it (to tell a moved window), when it differs from the pixels' bounds.</param>
    /// <param name="route">The spec route that produced the pixels.</param>
    /// <param name="crop">The part to keep, in native coordinates (<see cref="CaptureTarget.Crop"/>), or null for the whole frame.</param>
    public static CaptureShot Finish(CaptureLedger ledger, (RawFrame Frame, bool Quiescent) settled, Rect nativeBounds, WindowId? window, Rect? windowRect = null, string? route = null, Rect? crop = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        var (frame, quiet) = settled;
        if (crop is { } c)
        {
            // The window's own rectangle stays what a moved window is told by, not the crop's.
            if (window is not null) windowRect ??= nativeBounds;
            var cut = Crop(frame, nativeBounds, c);
            if (cut is null) return CaptureShot.Refused(RefusalCode.CaptureUnavailable, $"the region {c} is outside the captured {nativeBounds}");
            (frame, nativeBounds) = cut.Value;
        }
        if (IsBlack(frame)) return CaptureShot.Refused(RefusalCode.CaptureBlank, "a uniformly black frame (a permission denial or an undrawn window), not an image");
        var (image, media, bytes) = Encode(FitModel(frame));
        var id = ledger.Register(image.Width, image.Height, nativeBounds, window, windowRect);
        return CaptureShot.Taken(new CapturedImage(id, media, bytes, image.Width, image.Height, nativeBounds,
            nativeBounds.Width / image.Width, nativeBounds.Height / image.Height, quiet, route));
    }

    /// <summary>
    /// The part of a frame covering <paramref name="crop"/> (native coordinates; the frame covers <paramref name="bounds"/>),
    /// snapped outward to whole pixels and clipped to the frame, with the native rectangle those pixels cover. Null when
    /// nothing of the crop is inside the frame.
    /// </summary>
    public static (RawFrame Frame, Rect Native)? Crop(RawFrame frame, Rect bounds, Rect crop)
    {
        ArgumentNullException.ThrowIfNull(frame);
        double sx = frame.Width / bounds.Width, sy = frame.Height / bounds.Height;
        var x0 = Math.Clamp((int)Math.Floor((crop.X - bounds.X) * sx), 0, frame.Width);
        var y0 = Math.Clamp((int)Math.Floor((crop.Y - bounds.Y) * sy), 0, frame.Height);
        var x1 = Math.Clamp((int)Math.Ceiling((crop.X + crop.Width - bounds.X) * sx), 0, frame.Width);
        var y1 = Math.Clamp((int)Math.Ceiling((crop.Y + crop.Height - bounds.Y) * sy), 0, frame.Height);
        if (x1 <= x0 || y1 <= y0) return null;
        int w = x1 - x0, h = y1 - y0;
        var bgra = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            Buffer.BlockCopy(frame.Bgra, ((y0 + y) * frame.Width + x0) * 4, bgra, y * w * 4, w * 4);
        return (new RawFrame(w, h, bgra), new Rect(bounds.X + x0 / sx, bounds.Y + y0 / sy, w / sx, h / sy));
    }

    /// <summary>
    /// A frame that could not be read or settled, as a refusal: the route produced nothing usable here (capture_unavailable).
    /// </summary>
    public static CaptureShot NoFrame<T>(Evidence<T> settled) =>
        CaptureShot.Refused(RefusalCode.CaptureUnavailable, settled.Reason ?? "no frame");

    /// <summary>The image budget in base64 characters (spec capture.rules: 480,000).</summary>
    public const int ImageBudgetBase64 = 480_000;

    /// <summary>JPEG qualities tried in order when PNG is over budget (spec capture.rules).</summary>
    public static readonly int[] JpegQualities = [85, 70, 55, 40];

    /// <summary>
    /// PNG when it fits the budget, else the first JPEG quality that fits; when none does, the image is scaled to
    /// three quarters and tried again. The returned frame is the one encoded, so the ledger maps its pixels.
    /// </summary>
    public static (RawFrame Image, string MediaType, byte[] Bytes) Encode(RawFrame image)
    {
        ArgumentNullException.ThrowIfNull(image);
        static bool Fits(byte[] b) => (b.Length + 2) / 3 * 4 <= ImageBudgetBase64;
        while (true)
        {
            var png = Png(image);
            if (Fits(png)) return (image, "image/png", png);
            byte[] jpeg = [];
            foreach (var q in JpegQualities)
            {
                jpeg = Jpeg.Encode(image, q);
                if (Fits(jpeg)) return (image, "image/jpeg", jpeg);
            }
            if (image.Width <= 64 || image.Height <= 64) return (image, "image/jpeg", jpeg);
            image = Resize(image, Math.Max(1, image.Width * 3 / 4), Math.Max(1, image.Height * 3 / 4));
        }
    }

    private static Evidence<T> Fail<T>(Evidence<RawFrame> e) => e.IsAbsent ? Evidence<T>.Absent(e.Reason) : Evidence<T>.Unknown(e.Reason);
}

/// <summary>
/// The captures a session has shown, each bound to its image size, native bounds and window, so a coordinate
/// names the capture it was planned on (spec coordinates.rules, lessons ledger P8). Bounded: old ids expire.
/// </summary>
public sealed class CaptureLedger
{
    private readonly record struct Entry(int Width, int Height, Rect Native, WindowId? Window, Rect WindowRect);

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private readonly object _gate = new();
    private long _next;

    /// <summary>
    /// This ledger's generation, random per ledger: ids are <c>cap-&lt;generation&gt;-&lt;n&gt;</c>, so a helper that
    /// restarts (a fresh ledger) can never mint an id an earlier one gave out. An id the model still holds from the
    /// earlier helper is unknown here (capture_expired), never mapped through a different capture.
    /// </summary>
    public string Generation { get; } = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(3));

    public int Capacity { get; init; } = 64;

    /// <param name="windowRect">The window's rectangle when the capture was taken (default: <paramref name="native"/>), compared to tell a moved window.</param>
    public string Register(int width, int height, Rect native, WindowId? window, Rect? windowRect = null)
    {
        lock (_gate)
        {
            var id = "cap-" + Generation + "-" + (++_next).ToString(CultureInfo.InvariantCulture);
            _entries[id] = new Entry(width, height, native, window, windowRect ?? native);
            _order.Enqueue(id);
            while (_order.Count > Capacity) _entries.Remove(_order.Dequeue());
            return id;
        }
    }

    /// <summary>
    /// Records a capture registered elsewhere under its own id (a helper process's ledger, mirrored on the agent side so
    /// planning helpers such as <see cref="ToImage"/> and pre-checks see the same entries).
    /// </summary>
    public void Adopt(string captureId, int width, int height, Rect native, WindowId? window, Rect? windowRect = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(captureId);
        lock (_gate)
        {
            if (!_entries.ContainsKey(captureId)) _order.Enqueue(captureId);
            _entries[captureId] = new Entry(width, height, native, window, windowRect ?? native);
            while (_order.Count > Capacity) _entries.Remove(_order.Dequeue());
        }
    }

    /// <summary>A capture's image size, native bounds and window; false when unknown or expired.</summary>
    public bool TryGet(string captureId, out int width, out int height, out Rect native, out WindowId? window) =>
        TryGet(captureId, out width, out height, out native, out window, out _);

    /// <summary>As <see cref="TryGet(string, out int, out int, out Rect, out WindowId?)"/>, with the window's rectangle at capture time.</summary>
    public bool TryGet(string captureId, out int width, out int height, out Rect native, out WindowId? window, out Rect windowRect)
    {
        lock (_gate)
        {
            var ok = _entries.TryGetValue(captureId, out var e);
            (width, height, native, window, windowRect) = (e.Width, e.Height, e.Native, e.Window, e.WindowRect);
            return ok;
        }
    }

    /// <summary>The model-image point that maps to a native point (the inverse of <see cref="Map"/>), for planning from known bounds.</summary>
    public static (double X, double Y) ToImage(CapturedImage capture, double nativeX, double nativeY)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var n = capture.NativeBounds;
        return ((nativeX - n.X + 0.5) * capture.Width / n.Width - 0.5, (nativeY - n.Y + 0.5) * capture.Height / n.Height - 0.5);
    }

    /// <summary>The window a capture was taken of (null for a display or region).</summary>
    public WindowId? WindowOf(string captureId)
    {
        lock (_gate) return _entries.TryGetValue(captureId, out var e) ? e.Window : null;
    }

    /// <summary>
    /// Maps a model-image point to native input coordinates (spec coordinates.mapping:
    /// native = origin + clamp((u + 0.5) * native_size / image_size - 0.5, 0, native_size - 1)); a point outside
    /// the image is refused, never clamped; an unknown or expired capture is refused (capture_expired).
    /// </summary>
    public Evidence<(double X, double Y)> Map(ScreenPoint point)
    {
        ArgumentNullException.ThrowIfNull(point);
        Entry e;
        lock (_gate)
            if (!_entries.TryGetValue(point.CaptureId, out e)) return Evidence<(double, double)>.Absent($"capture {point.CaptureId} is unknown here (expired, or from an earlier computer helper); capture again");
        if (point.X < 0 || point.Y < 0 || point.X >= e.Width || point.Y >= e.Height)
            return Evidence<(double, double)>.Absent($"the point {point.X},{point.Y} is outside the {e.Width}x{e.Height} image");
        static double Axis(double u, int image, double native) => Math.Clamp((u + 0.5) * native / image - 0.5, 0, native - 1);
        return Evidence<(double, double)>.Known((e.Native.X + Axis(point.X, e.Width, e.Native.Width), e.Native.Y + Axis(point.Y, e.Height, e.Native.Height)));
    }
}
