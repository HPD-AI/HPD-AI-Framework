using HPD.Agent.ToolHarness.Browser.Connection;

namespace HPD.Agent.ToolHarness.Browser.Page;

/// <summary>What a tab's page asks for over the network, as far as it went wrong or is not answered. Method, address and status only: what is in them stays with the browser.</summary>
internal sealed class PageTraffic
{
    private const int Most = 50, MostOpen = 2000, AddressLength = 200;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _open = new(StringComparer.Ordinal);
    private readonly List<Note> _ended = [];
    private int _dropped;

    public void Started(string id, string method, string address)
    {
        // What the page has in itself is no request.
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        // The part after the question mark is where pages put names and keys.
        var shown = uri.GetLeftPart(UriPartial.Path);
        lock (_gate)
            if (_open.Count < MostOpen) _open[id] = $"{method} {(shown.Length > AddressLength ? shown[..AddressLength] + "…" : shown)}";
    }

    public void Answered(string id, int status) => End(id, status >= 400 ? $"{status}" : null);

    /// <param name="why">Null when the page itself gave it up, which is no failure.</param>
    public void Failed(string id, string? why) => End(id, why);

    private void End(string id, string? why)
    {
        lock (_gate)
            if (_open.Remove(id, out var request) && why is not null) Add(new(NoteKinds.RequestFailed, $"{request}: {why}"));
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

    /// <summary>What ended badly since the last mark, and what is on its way. Said once for what happened several times.</summary>
    public (IReadOnlyList<Note> Notes, int Total) Look()
    {
        lock (_gate)
        {
            List<Note> all = [.. _ended.Concat(_open.Values.Select(static r => new Note(NoteKinds.RequestPending, r))).GroupBy(static n => n).Select(static g => g.Count() == 1 ? g.Key : g.Key with { Text = $"{g.Key.Text} ({g.Count()} times)" })];
            return ([.. all.Take(Most)], all.Count + _dropped);
        }
    }
}

/// <summary>A dialog of the page's script (alert, confirm, prompt). While it is open the page stands still, and no script is answered.</summary>
internal sealed record PageDialog(string Type, string Message, string? Default)
{
    public BrowserException Refused(string tab) => new(Vocabulary.Refusal.DialogOpen, $"The page in {tab} asks and waits for an answer ({Type}): \"{Message}\"") { Hint = "{\"step\": \"answerDialog\", \"accept\": true} or false." };
}
