using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace HPD.Agent.ToolHarness.Computer.Linux.Wayland;

/// <summary>
/// sway's IPC (i3-ipc framing on $SWAYSOCK): the window geometry and focus that Wayland does not give clients, and
/// focusing a window. Compositor-specific by nature (spec coordinates.spaces.desktop_logical). JsonDocument only, so parsing stays trim- and AOT-safe.
/// </summary>
internal static class SwayIpc
{
    private const int RunCommand = 0, GetOutputs = 3, GetTree = 4;

    public static bool Available => !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("SWAYSOCK"));

    private static string? Request(int type, string payload)
    {
        var path = System.Environment.GetEnvironmentVariable("SWAYSOCK");
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path));
            var body = Encoding.UTF8.GetBytes(payload);
            var msg = new byte[14 + body.Length];
            Encoding.ASCII.GetBytes("i3-ipc").CopyTo(msg, 0);
            BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(6), body.Length);
            BinaryPrimitives.WriteInt32LittleEndian(msg.AsSpan(10), type);
            body.CopyTo(msg, 14);
            s.Send(msg);
            var head = Receive(s, 14);
            var len = BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(6));
            return Encoding.UTF8.GetString(Receive(s, len));
        }
        catch (SocketException) { return null; }
    }

    private static byte[] Receive(Socket s, int n)
    {
        var b = new byte[n];
        for (var got = 0; got < n;)
        {
            var r = s.Receive(b, got, n - got, SocketFlags.None);
            if (r <= 0) throw new SocketException();
            got += r;
        }
        return b;
    }

    /// <summary>The windows of the id's process: each with its content rectangle in layout coordinates, title and keyboard focus.</summary>
    public static IReadOnlyList<WindowCandidate<long>> Candidates(WindowId window)
    {
        if (!X11.X11Windows.TryPid(window, out var pid) || Request(GetTree, "") is not { } json) return [];
        using var doc = JsonDocument.Parse(json);
        var found = new List<WindowCandidate<long>>();
        Collect(doc.RootElement, pid, found);
        return found;
    }

    /// <summary>One container's content rectangle and focus now; null when it is gone.</summary>
    public static (Rect Content, bool Focused)? Window(WindowId window, long container) =>
        Candidates(window).FirstOrDefault(c => c.Id == container) is { } c ? (c.Rects[0], c.Active) : null;

    private static void Collect(JsonElement node, int pid, List<WindowCandidate<long>> found)
    {
        if (node.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.GetInt32() == pid
            && node.TryGetProperty("rect", out var rect) && node.TryGetProperty("id", out var id))
        {
            var r = RectOf(rect);
            // window_rect is the client's area inside the container (borders and title excluded), relative to rect.
            if (node.TryGetProperty("window_rect", out var wr) && wr.ValueKind == JsonValueKind.Object)
            {
                var w = RectOf(wr);
                r = new Rect(r.X + w.X, r.Y + w.Y, w.Width, w.Height);
            }
            found.Add(new(id.GetInt64(), node.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
                [r], node.TryGetProperty("focused", out var f) && f.ValueKind == JsonValueKind.True));
        }
        foreach (var key in new[] { "nodes", "floating_nodes" })
            if (node.TryGetProperty(key, out var kids))
                foreach (var k in kids.EnumerateArray()) Collect(k, pid, found);
    }

    /// <summary>
    /// What is drawn over a container at a layout point: a floating window over a tiled one, or a floating one raised later
    /// (sway lists them bottom to top). Null when it is on top, or when the tree does not say. Panels and notifications are not
    /// in the tree.
    /// </summary>
    public static string? Cover(long container, (double X, double Y) at)
    {
        if (Request(GetTree, "") is not { } json) return null;
        using var doc = JsonDocument.Parse(json);
        var order = new List<(long Id, string? Name)>();
        Drawn(doc.RootElement, at, order);
        return order.Count == 0 || order.All(o => o.Id != container) || order[^1].Id == container ? null
            : order[^1].Name is { } name ? $"the window \"{name}\"" : "another window";
    }

    /// <summary>The visible windows at a point, bottom to top.</summary>
    private static void Drawn(JsonElement node, (double X, double Y) at, List<(long, string?)> order)
    {
        if (node.TryGetProperty("pid", out _) && node.TryGetProperty("visible", out var v) && v.ValueKind == JsonValueKind.True
            && node.TryGetProperty("rect", out var rect) && RectOf(rect) is var r && at.X >= r.X && at.Y >= r.Y && at.X < r.X + r.Width && at.Y < r.Y + r.Height)
            order.Add((node.GetProperty("id").GetInt64(), node.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null));
        foreach (var key in new[] { "nodes", "floating_nodes" })
            if (node.TryGetProperty(key, out var kids))
                foreach (var k in kids.EnumerateArray()) Drawn(k, at, order);
    }

    /// <summary>The bounding box of the active outputs (the layout virtual pointers address).</summary>
    public static Rect? Layout()
    {
        var json = Request(GetOutputs, "");
        if (json is null) return null;
        using var doc = JsonDocument.Parse(json);
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var o in doc.RootElement.EnumerateArray())
        {
            if (o.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.False) continue;
            var r = RectOf(o.GetProperty("rect"));
            x0 = Math.Min(x0, r.X); y0 = Math.Min(y0, r.Y); x1 = Math.Max(x1, r.X + r.Width); y1 = Math.Max(y1, r.Y + r.Height);
        }
        return x0 == double.MaxValue ? null : new Rect(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>Focuses one container (a focus steal: only when the policy allows it).</summary>
    public static bool Focus(long container)
    {
        var json = Request(RunCommand, $"[con_id={container.ToString(CultureInfo.InvariantCulture)}] focus");
        if (json is null) return false;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray().All(r => r.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True);
    }

    private static Rect RectOf(JsonElement r) =>
        new(r.GetProperty("x").GetDouble(), r.GetProperty("y").GetDouble(), r.GetProperty("width").GetDouble(), r.GetProperty("height").GetDouble());
}
