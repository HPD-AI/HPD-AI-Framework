using System.Security.Cryptography;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser;

/// <summary>A picture that was taken, and of what: a point of it is a place of the page.</summary>
internal sealed record TakenPicture(string Name, BrowserTab Tab, int Documents, PagePart Part, int Width, int Height, string Of, string Hash)
{
    public (double X, double Y) PlaceOf(double x, double y) => (Part.X + x * Part.Width / Width, Part.Y + y * Part.Height / Height);

    /// <summary>Whether the page it is of is still there.</summary>
    public bool Stands => !Tab.Closed && Tab.Moves.Documents == Documents;
}

/// <summary>The pictures of a conversation. A name is given once.</summary>
internal sealed class BrowserPictures
{
    private const int Most = 30;
    private readonly List<TakenPicture> _all = [];

    /// <summary>The next one's number.</summary>
    public int Next { get; set; } = 1;

    public TakenPicture? Find(string name) { lock (_all) return _all.Find(p => p.Name == name); }

    /// <exception cref="BrowserException">There is none, or the page has gone elsewhere since.</exception>
    public TakenPicture Of(string name)
    {
        var picture = Find(name) ?? throw new BrowserException(Refusal.CaptureNotFound, $"There is no picture {name}.") { Hint = "Take one with BrowserCapture." };
        return picture.Stands ? picture : throw new BrowserException(Refusal.LayoutChanged, $"The page of {name} is gone.") { Hint = "Take a new picture." };
    }

    /// <summary>One of the last that shows the same, which the agent still has.</summary>
    public TakenPicture? Same(BrowserTab tab, string of, string hash, int keep) { lock (_all) return _all.TakeLast(Math.Max(0, keep - 1)).LastOrDefault(p => p.Tab == tab && p.Stands && p.Of == of && p.Hash == hash); }

    public void Add(TakenPicture picture) { lock (_all) { _all.Add(picture); if (_all.Count > Most) _all.RemoveAt(0); } }
}

/// <summary>A picture as it goes to a model, or why there is none.</summary>
internal sealed record Capturing(BrowserCaptureResult Result, byte[]? Image = null, string? MediaType = null);

/// <summary>Takes pictures of a page: of what is on the screen, of a thing, of a part of an earlier one, or of a short page. It changes nothing.</summary>
internal static class BrowserCapturer
{
    private const int MostWide = 1366, MostHigh = 768, MostHighWhole = 1568, MostScreens = 3, MostLarger = 4, LargePng = 1_500_000;
    private static readonly TimeSpan Calm = TimeSpan.FromMilliseconds(800);

    public static async Task<Capturing> RunAsync(BrowserConversation conversation, string? tabName, On? on, bool whole, bool labels, int keep, CancellationToken cancellationToken)
    {
        await conversation.Acting.WaitAsync(cancellationToken).ConfigureAwait(false);
        PageActor? actor = null;
        try
        {
            var tab = on?.Capture is { } earlier && tabName is null ? conversation.Pictures.Of(earlier).Tab : conversation.TabNamed(tabName);
            actor = new PageActor(conversation.Hub, conversation, tab);
            await actor.WhereAsync(cancellationToken).ConfigureAwait(false);
            return Clean(await TakeAsync(conversation, actor, on, whole, labels, keep, cancellationToken).ConfigureAwait(false));
        }
        catch (BrowserException e) { return Clean(new(new() { Ok = false, Error = e.Error, Page = actor?.Tab.Seen })); }
        finally { conversation.Acting.Release(); }

        Capturing Clean(Capturing taken) => taken with { Result = conversation.Blanks.Of(taken.Result, BrowserJson.Default.BrowserCaptureResult) };
    }

    public static async Task<Capturing> TakeAsync(BrowserConversation conversation, PageActor actor, On? on, bool whole, bool labels, int keep, CancellationToken cancellationToken)
    {
        var tab = actor.Tab;
        List<Note> notes = [];
        var calm = await actor.CalmAsync(Calm, cancellationToken).ConfigureAwait(false);
        var screen = await actor.ScreenAsync(cancellationToken).ConfigureAwait(false);
        var (part, what, of, larger) = (screen.Sight, (On?)null, "screen", 1.0);
        if (whole)
        {
            var screens = screen.Height / screen.Sight.Height;
            if (screens > MostScreens) throw new BrowserException(Refusal.PageTooLong, $"The page has {screens:0.#} screens, and a picture of more than {MostScreens} cannot be read.") { Hint = "BrowserObserve's tree with maxDepth 1 shows what it has; give on for a part of it." };
            (part, of) = (new(0, 0, screen.Sight.Width, screen.Height), "whole");
        }
        else if (on?.Capture is { } name)
        {
            var from = conversation.Pictures.Of(name);
            if (from.Tab != tab) throw new BrowserException(Refusal.InvalidStep, $"{name} is of tab {from.Tab.Name}.");
            if (on.X + on.Width > from.Width + 1 || on.Y + on.Height > from.Height + 1) throw new BrowserException(Refusal.InvalidStep, $"{name} is {from.Width} x {from.Height}, and the part reaches beyond it.");
            var ((x, y), (right, bottom)) = (from.PlaceOf(on.X!.Value, on.Y!.Value), from.PlaceOf(on.X.Value + on.Width!.Value, on.Y.Value + on.Height!.Value));
            (part, of, larger) = (new(x, y, right - x, bottom - y), $"{x:0},{y:0},{right:0},{bottom:0}", MostLarger);
            if (actor.Protocol == BrowserProtocol.Bidi) notes.Add(new(NoteKinds.Warning, "This browser cannot draw it larger than it is."));
        }
        else if (on is not null)
        {
            (part, what) = await actor.RegionAsync(await actor.WhichAsync(on, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            of = what.Ref!;
        }

        var scale = Math.Min(larger, Math.Min(MostWide / part.Width, (whole ? MostHighWhole : MostHigh) / part.Height));
        var type = "image/png";
        var (image, width, height) = await actor.TakeAsync(part, scale, screen.Sight, false, cancellationToken).ConfigureAwait(false);
        if (image.Length > LargePng) ((image, width, height), type) = (await actor.TakeAsync(part, scale, screen.Sight, true, cancellationToken).ConfigureAwait(false), "image/jpeg");

        var hash = Convert.ToHexString(SHA256.HashData(image));
        if (!calm) notes.Add(new(NoteKinds.Warning, "The page does not stand still, so what the picture shows may have moved."));
        if (conversation.Pictures.Same(tab, of, hash, keep) is { } same)
        {
            notes.Add(new(NoteKinds.Repeated, $"Nothing looks different from {same.Name}, so no picture comes."));
            return new(Answer(new(same.Name, same.Width, same.Height, calm, what)));
        }

        var picture = new TakenPicture($"cap-{conversation.Pictures.Next++}", tab, tab.Moves.Documents, part, width, height, of, hash);
        await actor.RememberAsync(picture.Name, part, cancellationToken).ConfigureAwait(false);
        conversation.Pictures.Add(picture);
        // Each can be put into a step as it is.
        IReadOnlyList<On>? all = !labels ? null : [.. (await actor.LabelsAsync(part, cancellationToken).ConfigureAwait(false)).Select(l => l.What.On with
            { Capture = picture.Name, X = Math.Round((l.X - part.X) * width / part.Width), Y = Math.Round((l.Y - part.Y) * height / part.Height) })];
        var result = Answer(new(picture.Name, width, height, calm, what, all));
        if (all is not null) await actor.ToldAsync(System.Text.Json.JsonSerializer.Serialize(result, BrowserJson.Default.BrowserCaptureResult), cancellationToken).ConfigureAwait(false);
        return new(result, image, type);

        BrowserCaptureResult Answer(Picture got) => new() { Ok = true, Page = tab.Seen, Got = got, Notes = notes.Count > 0 ? notes : null };
    }
}
