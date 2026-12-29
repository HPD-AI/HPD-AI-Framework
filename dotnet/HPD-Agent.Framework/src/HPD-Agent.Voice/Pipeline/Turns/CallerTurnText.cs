using System.Text;

namespace HPD.Agent.Voice.Pipeline.Turns;

/// <summary>
/// The text of the caller's pending turn, assembled from the STT leg's transcripts: each utterance's final text in order,
/// then the latest interim text of an utterance not yet final. The session sends <see cref="Text"/> when the reducer
/// commits and clears it after.
/// </summary>
/// <remarks>
/// <para>
/// An interim replaces the interim before it (it is the utterance so far); a final closes the utterance and drops the
/// interim. A final repeated with the same message id and text is taken once. Text is trimmed and Unicode-normalized (NFC).
/// </para>
/// <para>
/// Speech already sent is not taken again (decision D16): after <see cref="Sent"/> or <see cref="Clear"/>, a transcript of
/// an utterance the turn held (same message id), or a final of a commit the turn asked for (<see cref="CommitRequested"/>)
/// or held, is refused. So a final that arrives after its turn was sent with interim text is dropped, not a new turn.
/// </para>
/// </remarks>
internal sealed class CallerTurnText
{
    private const int SentIdsKept = 32;

    private readonly List<string> _finals = [];
    private readonly Queue<string> _sentIds = new();
    private readonly HashSet<string> _turnMessageIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _turnCommits = new(StringComparer.Ordinal);
    private readonly Queue<string> _sentCommits = new();
    private (string MessageId, string Text)? _lastFinal;
    private string? _interim;

    /// <summary>The id of the user message the turn becomes: the first transcript's, unless a sent turn already used it.</summary>
    public string? MessageId { get; private set; }

    /// <summary>Whether no text is pending.</summary>
    public bool IsEmpty => _finals.Count == 0 && _interim is null;

    /// <summary>Whether the pending text ends with interim text, which STT may still change.</summary>
    public bool EndsWithInterim => _interim is not null;

    /// <summary>The pending text: the finals, then the latest interim, separated by spaces.</summary>
    public string Text
    {
        get
        {
            var text = new StringBuilder();
            foreach (var final in _finals)
                Append(text, final);
            if (_interim is not null)
                Append(text, _interim);
            return text.ToString();
        }
    }

    /// <summary>The STT leg commits the turn's latest speech under <paramref name="commitId"/>.</summary>
    public void CommitRequested(string commitId)
    {
        ArgumentException.ThrowIfNullOrEmpty(commitId);
        _turnCommits.Add(commitId);
    }

    /// <summary>
    /// Takes one transcript update. Returns false, taking nothing, for a transcript of speech already sent or dropped (its
    /// utterance or its commit belonged to an earlier turn): the session gives it to no one.
    /// </summary>
    public bool Add(CallerTranscript transcript)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        if (_sentIds.Contains(transcript.MessageId) ||
            (transcript.CommitId is { } commit && _sentCommits.Contains(commit)))
            return false;

        var text = Normalize(transcript.Text);
        if (transcript.CommitId is { } answered)
            _turnCommits.Add(answered);
        if (transcript.IsFinal)
        {
            _interim = null;
            if (text.Length == 0 || _lastFinal == (transcript.MessageId, text))
                return true;
            _lastFinal = (transcript.MessageId, text);
            _finals.Add(text);
        }
        else if (text.Length > 0)
        {
            _interim = text;
        }
        else
        {
            return true;
        }

        _turnMessageIds.Add(transcript.MessageId);
        MessageId ??= transcript.MessageId;
        return true;
    }

    /// <summary>Drops text that is not final: the call is over, and no final will replace it.</summary>
    public void DropInterim() => _interim = null;

    /// <summary>
    /// The turn was sent: clears it, and keeps its utterances' message ids and its commits so a later transcript of the
    /// same speech is refused and a later turn does not reuse the id.
    /// </summary>
    public void Sent() => Clear();

    /// <summary>Drops the pending text, keeping its utterances and commits as done (see <see cref="Sent"/>).</summary>
    public void Clear()
    {
        foreach (var id in _turnMessageIds)
            Remember(_sentIds, id);
        foreach (var commit in _turnCommits)
            Remember(_sentCommits, commit);
        _turnMessageIds.Clear();
        _turnCommits.Clear();
        _finals.Clear();
        _interim = null;
        MessageId = null;
    }

    private static void Remember(Queue<string> kept, string id)
    {
        if (kept.Contains(id))
            return;
        kept.Enqueue(id);
        if (kept.Count > SentIdsKept)
            kept.Dequeue();
    }

    internal static string Normalize(string? text) =>
        string.IsNullOrWhiteSpace(text) ? string.Empty : text.Trim().Normalize(NormalizationForm.FormC);

    private static void Append(StringBuilder text, string part)
    {
        if (text.Length > 0)
            text.Append(' ');
        text.Append(part);
    }
}

/// <summary>
/// Short acknowledgements a caller says while the agent speaks ("mm-hm", "right"): with
/// <see cref="VoiceTurnSettings.IgnoreBackchannels"/> they do not start a turn. A rule-based list (proposal 7.2, layer 4
/// default), in English. Hesitations ("um", "uh") count too: see <see cref="Fillers"/>.
/// </summary>
internal static class Backchannels
{
    private static readonly HashSet<string> Phrases = new(StringComparer.Ordinal)
    {
        "mm", "mmm", "mhm", "mm hm", "mm hmm", "hm", "hmm", "uh huh", "uh hu", "ah", "oh",
        "yeah", "yep", "yup", "ya", "right", "ok", "okay", "alright", "all right", "sure", "cool",
        "got it", "i see", "uh huh yeah", "yeah yeah", "right right", "okay okay", "mhm mhm"
    };

    /// <summary>Whether <paramref name="text"/> is only an acknowledgement, or only hesitation.</summary>
    public static bool IsBackchannel(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;
        return Phrases.Contains(string.Join(' ', Fillers.Words(text))) || Fillers.IsOnlyFillers(text);
    }
}

/// <summary>
/// Hesitation words ("um", "uh", "er"): no content of their own. A turn whose text is only these is not sent (with
/// <see cref="VoiceTurnSettings.IgnoreBackchannels"/>); a turn that ends with one sounds unfinished and waits longer
/// (<see cref="EndOfTurnReducer"/>); they do not count toward <see cref="VoiceBargeInSettings.MinWords"/>. In English, like
/// <see cref="Backchannels"/>.
/// </summary>
internal static class Fillers
{
    private static readonly HashSet<string> Words_ = new(StringComparer.Ordinal)
    {
        // Not "hm", "mm" and the like: they are acknowledgements (Backchannels) as often as hesitation.
        "um", "umm", "ummm", "uhm", "uh", "uhh", "uhhh", "er", "erm", "ehm"
    };

    /// <summary>Whether <paramref name="word"/> (lower case, letters only) is a hesitation.</summary>
    public static bool IsFiller(string word) => Words_.Contains(word);

    /// <summary>Whether <paramref name="text"/> has words and all of them are hesitations.</summary>
    public static bool IsOnlyFillers(string? text)
    {
        var any = false;
        foreach (var word in Words(text))
        {
            if (!IsFiller(word))
                return false;
            any = true;
        }
        return any;
    }

    /// <summary>Whether the last word of <paramref name="text"/> is a hesitation: the caller is still thinking.</summary>
    public static bool EndsWithFiller(string? text)
    {
        string? last = null;
        foreach (var word in Words(text))
            last = word;
        return last is not null && IsFiller(last);
    }

    /// <summary>The words of <paramref name="text"/> that are not hesitations.</summary>
    public static int CountContentWords(string? text)
    {
        var count = 0;
        foreach (var word in Words(text))
        {
            if (!IsFiller(word))
                count++;
        }
        return count;
    }

    /// <summary>The words of <paramref name="text"/>, lower case, letters and apostrophes only.</summary>
    public static IEnumerable<string> Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            yield break;
        var word = new StringBuilder();
        foreach (var c in text.Normalize(NormalizationForm.FormC).ToLowerInvariant())
        {
            if (char.IsLetter(c) || c == '\'')
            {
                word.Append(c);
            }
            else if (word.Length > 0)
            {
                yield return word.ToString();
                word.Clear();
            }
        }
        if (word.Length > 0)
            yield return word.ToString();
    }
}
