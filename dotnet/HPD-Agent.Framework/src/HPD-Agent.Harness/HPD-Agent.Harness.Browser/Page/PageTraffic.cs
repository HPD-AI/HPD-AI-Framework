using HPD.Agent.ToolHarness.Browser.Connection;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What a tab's page asks for over the network, as far as it went wrong or is not answered. Method, address and status only: what is in them stays with the browser.</summary>
internal sealed class PageTraffic
{
    private const int Most = 50, MostOpen = 2000, AddressLength = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Request, long At)> _open = new(StringComparer.Ordinal);
    private readonly List<Note> _ended = [];
    private int _dropped;
    private long _sequence;

    /// <summary>How many were asked for so far.</summary>
    public long Sequence { get { lock (_gate) return _sequence; } }

    /// <summary>How many that were asked for after this one are not answered yet, and how many there were.</summary>
    public int OpenSince(long sequence) { lock (_gate) return _open.Values.Count(r => r.At > sequence); }
    public int CountSince(long sequence) { lock (_gate) return (int)(_sequence - sequence); }

    public void Started(string id, string method, string address)
    {
        // What the page has in itself is no request.
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        // The part after the question mark is where pages put names and keys.
        var shown = uri.GetLeftPart(UriPartial.Path);
        lock (_gate)
            if (_open.Count < MostOpen) _open[id] = ($"{method} {(shown.Length > AddressLength ? shown[..AddressLength] + "…" : shown)}", ++_sequence);
    }

    public void Answered(string id, int status) => End(id, status >= 400 ? $"{status}" : null);

    /// <param name="why">Null when the page itself gave it up, which is no failure.</param>
    public void Failed(string id, string? why) => End(id, why == "NS_BINDING_ABORTED" ? null : why);

    private void End(string id, string? why)
    {
        lock (_gate)
            if (_open.Remove(id, out var open) && why is not null) Add(new(NoteKinds.RequestFailed, $"{open.Request}: {why}"));
    }

    public void Add(Note note)
    {
        lock (_gate)
            if (_ended.Count < Most) _ended.Add(note);
            else _dropped++;
    }

    /// <summary>From here on is what comes of what is done next.</summary>
    public void Mark()
    {
        lock (_gate) { _ended.Clear(); _dropped = 0; }
    }

    /// <summary>
    /// What the agent should hear of unasked: what went wrong with the page's own site, and what sends something. Trackers that are not let through and pictures that are late say nothing of a step.
    /// </summary>
    public IReadOnlyList<Note> Telling(string? address)
    {
        var site = Site(address);
        return [.. Look().Notes.Where(n => n.Kind == NoteKinds.Download || n.Text.Split(' ', 3) is [var method, var at, ..] && (method is not ("GET" or "HEAD" or "OPTIONS") ? site is null || Site(at) == site
            : Site(at) == site && !Dressing(at))).Take(3)];

        static string? Site(string? of) => Uri.TryCreate(of, UriKind.Absolute, out var uri) && uri.Host is { Length: > 0 } host ? string.Join('.', host.Split('.')[^Math.Min(2, host.Split('.').Length)..]) : null;
        static bool Dressing(string at) => at.TrimEnd(':').Split('/')[^1].Split('.') is [_, .., var end] && end is "png" or "jpg" or "jpeg" or "gif" or "svg" or "webp" or "avif" or "ico" or "woff" or "woff2" or "css" or "map" or "mp4";
    }

    /// <summary>What ended badly since the last mark, and what is on its way. Said once for what happened several times.</summary>
    public (IReadOnlyList<Note> Notes, int Total) Look()
    {
        lock (_gate)
        {
            List<Note> all = [.. _ended.Concat(_open.Values.Select(static r => new Note(NoteKinds.RequestPending, r.Request))).GroupBy(static n => n).Select(static g => g.Count() == 1 ? g.Key : g.Key with { Text = $"{g.Key.Text} ({g.Count()} times)" })];
            return ([.. all.Take(Most)], all.Count + _dropped);
        }
    }
}

/// <summary>A dialog of the page's script (alert, confirm, prompt). While it is open the page stands still, and no script is answered.</summary>
internal sealed record PageDialog(string Type, string Message, string? Default)
{
    /// <summary>BiDi: the frame that asks.</summary>
    public string? Frame { get; init; }

    /// <summary>What it asks, for who has to answer.</summary>
    public string Told(string tab) => $"The page in {tab} asks ({Type}): \"{Message}\"{(Default is { Length: > 0 } ? $", with \"{Default}\" as the answer that stands there" : "")}. Nothing else can be done until it is answered, with {{\"step\": \"answerDialog\", \"accept\": true}} or false.";

    public BrowserException Refused(string tab) => new(Vocabulary.Refusal.DialogOpen, $"The page in {tab} asks and waits for an answer ({Type}): \"{Message}\"") { Hint = "{\"step\": \"answerDialog\", \"accept\": true} or false." };
}
