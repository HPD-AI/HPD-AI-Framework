using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>A part of a page, counted from its top.</summary>
internal readonly record struct PagePart(double X, double Y, double Width, double Height);

/// <summary>What of a page is on the screen, and how large all of it is.</summary>
internal sealed record PageScreen(PagePart Sight, double Height);

/// <param name="Hit">The very thing at the point, for the press.</param>
internal sealed record PagePointed(double X, double Y, string Hit, PageThing What);

internal sealed partial class PageActor
{
    /// <summary>A tab behind another one may draw nothing.</summary>
    private static readonly TimeSpan Draws = TimeSpan.FromSeconds(4);

    /// <summary>Waits until the page stands still, and says whether it does.</summary>
    public async Task<bool> CalmAsync(TimeSpan most, CancellationToken cancellationToken) =>
        (await SayAsync(Whole, "calm", new() { ["most"] = most.TotalMilliseconds }, cancellationToken).ConfigureAwait(false)).GetProperty("calm").GetBoolean();

    public async Task<PageScreen> ScreenAsync(CancellationToken cancellationToken)
    {
        var said = await SayAsync(Whole, "screen", [], cancellationToken).ConfigureAwait(false);
        return new(Part(said), said.GetProperty("all").GetDouble());
    }

    private static PagePart Part(JsonElement said) => new(said.GetProperty("x").GetDouble(), said.GetProperty("y").GetDouble(), said.GetProperty("width").GetDouble(), said.GetProperty("height").GetDouble());

    /// <summary>Where a thing is in the tab's page, in sight or not. Nothing is scrolled for it.</summary>
    public async Task<(PagePart Part, On What)> RegionAsync(PageFind thing, CancellationToken cancellationToken)
    {
        var said = await SayAsync(thing.Place, "region", new() { ["on"] = thing.Ref }, cancellationToken).ConfigureAwait(false);
        switch (Text(said, "no")) { case "gone": throw Gone(thing.Ref); case not null: throw Unseen(); }
        var (part, what) = (Part(said), What(said)!.On);
        for (var at = thing.Place; at.Parent is { } parent; at = parent)
        {
            var inner = Part(await SayAsync(at, "screen", [], cancellationToken).ConfigureAwait(false));
            said = await SayAsync(parent, "around", new() { ["on"] = at.Within, ["x"] = part.X, ["y"] = part.Y, ["width"] = part.Width, ["height"] = part.Height, ["left"] = inner.X, ["top"] = inner.Y }, cancellationToken).ConfigureAwait(false);
            part = Text(said, "no") is null ? Part(said) : throw Unseen();
        }
        return (part, what);

        BrowserException Unseen() => new(Refusal.ElementHidden, $"Nothing of {thing.Ref} can be seen where it is.") { Hint = $"{{\"step\": \"scroll\", \"to\": {{\"ref\": \"{thing.Ref}\"}}}} brings it into sight." };
    }

    /// <summary>Keeps what stands where in a picture, so that a point of it can be found again.</summary>
    public async Task RememberAsync(string capture, PagePart part, CancellationToken cancellationToken) =>
        await SayAsync(Whole, "remember", new() { ["capture"] = capture, ["x"] = part.X, ["y"] = part.Y, ["width"] = part.Width, ["height"] = part.Height }, cancellationToken).ConfigureAwait(false);

    /// <summary>What is at a place that a picture showed, brought into sight.</summary>
    /// <exception cref="BrowserException">It is something else now.</exception>
    public async Task<PagePointed> PointedAsync(string capture, double x, double y, CancellationToken cancellationToken)
    {
        var said = await SayAsync(Whole, "pointed", new() { ["capture"] = capture, ["x"] = x, ["y"] = y }, cancellationToken).ConfigureAwait(false);
        if (Text(said, "no") is not null) throw Changed(capture);
        return new(said.GetProperty("x").GetDouble(), said.GetProperty("y").GetDouble(), Text(said, "hit")!, What(said)!);
    }

    internal static BrowserException Changed(string capture) => new(Refusal.LayoutChanged, $"What {capture} showed there has changed, moved or is covered.") { Hint = "Take a new picture, and point into that one." };

    public async Task<IReadOnlyList<(PageThing What, double X, double Y)>> LabelsAsync(PagePart part, CancellationToken cancellationToken) =>
        [.. (await SayAsync(Whole, "labels", new() { ["x"] = part.X, ["y"] = part.Y, ["width"] = part.Width, ["height"] = part.Height }, cancellationToken).ConfigureAwait(false)).GetProperty("labels").EnumerateArray()
            .Select(static l => (Thing(l), l.GetProperty("x").GetDouble(), l.GetProperty("y").GetDouble()))];

    /// <summary>Brings the pointer to a point of a picture, and looks once more, as for anything else that is pressed.</summary>
    public async Task<(PagePoint At, PageMark Mark)> AimAsync(string capture, double x, double y, Func<Task<PageMark>> mark, CancellationToken cancellationToken)
    {
        var first = await PointedAsync(capture, x, y, cancellationToken).ConfigureAwait(false);
        PagePoint At(PagePointed p) => new(Whole, p.X, p.Y, p.X, p.Y, false, p.What);
        await PointAsync(At(first), cancellationToken).ConfigureAwait(false);
        var marked = await mark().ConfigureAwait(false);
        var now = await PointedAsync(capture, x, y, cancellationToken).ConfigureAwait(false);
        if (now.Hit != first.Hit || (await SayAsync(Whole, "arm", new() { ["on"] = now.Hit, ["x"] = now.X, ["y"] = now.Y }, cancellationToken).ConfigureAwait(false)).TryGetProperty("no", out _)) throw Changed(capture);
        return (At(now), marked);
    }

    // ------------------------------------------------------------------ taking it

    /// <summary>A picture of a part of the page, and its size in pixels.</summary>
    /// <param name="scale">How much larger or smaller it is made. Only Chrome can.</param>
    /// <param name="sight">What is on the screen: a part beyond it is drawn for the picture, without scrolling.</param>
    public async Task<(byte[] Image, int Width, int Height)> TakeAsync(PagePart part, double scale, PagePart sight, bool jpeg, CancellationToken cancellationToken)
    {
        var beyond = part.X < sight.X - 1 || part.Y < sight.Y - 1 || part.X + part.Width > sight.X + sight.Width + 1 || part.Y + part.Height > sight.Y + sight.Height + 1;
        var values = new StepValues { ["frame"] = Tab.Id, ["x"] = part.X, ["y"] = part.Y, ["width"] = part.Width, ["height"] = part.Height, ["scale"] = scale, ["format"] = jpeg ? "jpeg" : "png", ["type"] = jpeg ? "image/jpeg" : "image/png", ["origin"] = beyond ? "document" : "viewport" };
        if (jpeg) values["quality"] = Protocol == BrowserProtocol.Cdp ? 80 : 0.8;
        if (beyond) values["beyond"] = true;
        else if (Protocol == BrowserProtocol.Bidi) (values["x"], values["y"]) = (part.X - sight.X, part.Y - sight.Y);

        var taking = RunAsync(BrowserAction.Screenshot, values, cancellationToken);
        if (Protocol == BrowserProtocol.Cdp && await Task.WhenAny(taking, Task.Delay(Draws, cancellationToken)).ConfigureAwait(false) != taking)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // It answers the first one then as well.
            await Hub.Client.SendAsync("Page.bringToFront", "{}"u8.ToArray(), Tab.Session, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        await taking.ConfigureAwait(false);
        var image = values.Last.GetProperty("data").GetBytesFromBase64();
        var (width, height) = Size(image);
        return (image, width, height);
    }

    /// <summary>How large a PNG or a JPEG is: its beginning says it.</summary>
    internal static (int Width, int Height) Size(ReadOnlySpan<byte> image)
    {
        if (image.Length > 24 && image[1..4].SequenceEqual("PNG"u8)) return (BinaryPrimitives.ReadInt32BigEndian(image[16..]), BinaryPrimitives.ReadInt32BigEndian(image[20..]));
        for (var i = 2; i + 9 < image.Length && image[i] == 0xFF; i += 2 + BinaryPrimitives.ReadUInt16BigEndian(image[(i + 2)..]))
            if (image[i + 1] is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC)) return (BinaryPrimitives.ReadUInt16BigEndian(image[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(image[(i + 5)..]));
        throw new BrowserException(Refusal.BrowserError, "The browser gave a picture that is none.");
    }
}
