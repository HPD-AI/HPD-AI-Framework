using System.Text;
using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;
using HPD.Audio.Calls;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice;

/// <summary>
/// Answers permission requests on a call (<see cref="VoiceSettings.Approvals"/>): the prompt is spoken, the caller answers by
/// voice or keypad, and the answer goes through <see cref="AgentChannel.RespondAsync"/> with the caller as responder.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Only permission requests with an approve or deny choice, one at a time in the order they opened. Choice ids
/// always come from the request; feedback choices are not offered. Other requests stay pending for other clients.</item>
/// <item>The prompt numbers the approve and deny choices in the request's order: "Press 1 or say yes to allow." Keys are
/// offered with <see cref="VoiceApprovals.SpeechOrDtmf"/> on a phone line (any call but a browser's WebRTC call); a
/// keypress is taken with <see cref="VoiceApprovals.SpeechOrDtmf"/> on any call.</item>
/// <item>While a request waits, the caller's speech answers it instead of becoming a turn (it would interrupt the turn that
/// waits). Speech is matched by keyword (yes and no words, or a choice's label), never by a model; anything else is
/// unclear. An unclear answer gets the prompt once more; a second, or silence for <see cref="VoiceSettings.ApprovalTimeout"/>
/// after the prompt, selects the deny choice. With no deny choice the request stays pending and the caller is told.</item>
/// <item>The first answer wins: when the request closes elsewhere (an operator's dashboard), the prompt stops and the
/// caller's answer is not sent.</item>
/// <item><see cref="VoiceApprovals.Off"/>: the caller is told the agent waits for approval, and other clients answer.</item>
/// </list>
/// </remarks>
internal sealed class CallApprovals : IAsyncDisposable
{
    internal const string WaitingNotice = "I'm waiting for someone to approve this.";
    internal const string FollowUpNotice = "I'll wait for someone else to answer that.";
    internal const string NotUnderstood = "Sorry, I didn't catch that.";

    private static readonly HashSet<string> YesWords = new(StringComparer.Ordinal)
    {
        "yes", "yeah", "yea", "yep", "yup", "sure", "ok", "okay", "approve", "approved", "allow", "allowed", "confirm",
        "confirmed", "correct", "affirmative", "absolutely", "definitely", "certainly", "proceed"
    };

    private static readonly string[] YesPhrases = ["go ahead", "do it", "please do", "that s fine", "sounds good"];

    private static readonly HashSet<string> NoWords = new(StringComparer.Ordinal)
    {
        "no", "nope", "nah", "deny", "denied", "cancel", "stop", "decline", "reject", "negative", "dont", "never", "wait"
    };

    private static readonly string[] NoPhrases = ["don t", "do not", "not now", "hold on"];

    // Doubt is unclear, whatever yes or no words it holds: "not sure" is no yes, "don't know" no no.
    private static readonly string[] UnsurePhrases = ["not sure", "don t know", "do not know", "no idea", "not yet", "maybe", "i guess"];

    private static readonly string[] Numbers = ["one", "two", "three", "four", "five", "six", "seven", "eight", "nine"];

    private readonly AgentChannel _channel;
    private readonly ChannelParticipant _caller;
    private readonly AudioCall _call;
    private readonly VoiceSettings _voice;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly bool _acceptsSpeech;
    private readonly bool _acceptsKeys;
    private readonly bool _offersKeys;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Queue<Pending> _queue = new();
    private readonly List<Task> _work = [];
    private readonly CancellationTokenSource _stop = new();
    private Pending? _current;
    private ICallAnnouncer? _announcer;

    public CallApprovals(VoiceCallSetup setup, TimeProvider time, ILogger logger)
    {
        _channel = setup.Channel;
        _caller = setup.Caller;
        _call = setup.Call;
        _voice = setup.Voice;
        _time = time;
        _logger = logger;
        var phoneLine = setup.Call is not HPD.Audio.WebRTC.WebRtcAudioCall;
        var mode = setup.Voice.Approvals;
        // A chat call hears the answer through its speech to text; a realtime call commits it to the realtime session as an
        // answer, not a turn, and hears the session's transcript of it (RealtimeCallLeg).
        _acceptsSpeech = mode != VoiceApprovals.Off;
        _acceptsKeys = mode == VoiceApprovals.SpeechOrDtmf;
        _offersKeys = _acceptsKeys && phoneLine;
    }

    /// <summary>The caller answers requests: by voice, or by a keypad the prompt offers.</summary>
    private bool Answers => _acceptsSpeech || _offersKeys;

    /// <summary>True while a request waits for the caller's answer: their speech answers it instead of being a turn.</summary>
    public bool IsWaiting => Volatile.Read(ref _current) is not null;

    /// <summary>Speaks prompts with <paramref name="announcer"/>: the call's outbound speech, or the realtime leg's.</summary>
    public void UseAnnouncer(ICallAnnouncer announcer) => Volatile.Write(ref _announcer, announcer);

    /// <summary>Reads keypresses while requests wait, until the call ends.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (!_acceptsKeys)
            return;
        try
        {
            await foreach (var dtmf in _call.ReadDtmfAsync(cancellationToken).ConfigureAwait(false))
                await PressAsync(dtmf.Digit, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Takes the channel's next output: requests opening and closing.</summary>
    public async ValueTask OnOutputAsync(ChannelOutput output, CancellationToken cancellationToken)
    {
        switch (output)
        {
            case ChannelOutput.Request { IsLive: true, Prompt: { Answerable: true } prompt } request
                when request.Source.Event is PermissionRequestEvent:
            {
                ChannelRequestChoice[] offered =
                    [.. prompt.Choices.Where(static choice => choice.Kind is ChannelRequestChoiceKind.Approve or ChannelRequestChoiceKind.Deny)];
                if (!Answers || offered.Length == 0)
                {
                    Announce(WaitingNotice);
                    return;
                }
                await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    _queue.Enqueue(new Pending(request.RequestId, prompt, offered));
                    if (_current is null)
                        StartNextLocked();
                }
                finally
                {
                    _lock.Release();
                }
                return;
            }
            case ChannelOutput.RequestClosed closed:
            {
                var stopPrompt = false;
                await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (_current is { } current && current.RequestId == closed.RequestId)
                    {
                        // Answered elsewhere first (or ended): the caller is no longer asked.
                        EndCurrentLocked();
                        stopPrompt = true;
                        StartNextLocked();
                    }
                    else if (_queue.Any(pending => pending.RequestId == closed.RequestId))
                    {
                        var rest = _queue.Where(pending => pending.RequestId != closed.RequestId).ToArray();
                        _queue.Clear();
                        foreach (var pending in rest)
                            _queue.Enqueue(pending);
                    }
                }
                finally
                {
                    _lock.Release();
                }
                if (stopPrompt && Volatile.Read(ref _announcer) is { } announcer && !IsWaiting)
                    await StopQuietlyAsync(announcer).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// The caller's committed speech while a request waits. True when it answered (or was unclear about) the request;
    /// false when no request waits, so it is an ordinary turn.
    /// </summary>
    public ValueTask<bool> HearAsync(string text, CancellationToken cancellationToken) =>
        HearAsync(text, answering: null, cancellationToken);

    /// <summary>
    /// The caller's committed speech while a request waits. True when it answered (or was unclear about) the request,
    /// after <paramref name="answering"/> ran and before the answer is given; false when no request waits, so it is an
    /// ordinary turn.
    /// </summary>
    /// <param name="text">What the caller said; empty when nothing was heard (unclear).</param>
    /// <param name="answering">
    /// Called once the speech is taken as the answer (or an unclear one), before the answer goes to the channel and the
    /// turn that waits resumes: the realtime leg removes the answer from the model's conversation here.
    /// </param>
    /// <param name="cancellationToken">Cancels waiting for the request's state.</param>
    public async ValueTask<bool> HearAsync(string text, Func<ValueTask>? answering, CancellationToken cancellationToken)
    {
        if (!_acceptsSpeech)
            return false;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        Answer? answer;
        try
        {
            if (_current is not { } current)
                return false;
            answer = Decide(current, Match(text, current.Offered));
        }
        finally
        {
            _lock.Release();
        }
        if (answering is not null)
        {
            try
            {
                await answering().ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogDebug(exception, "Call {CallId}: preparing the caller's answer failed; it is given anyway.", _call.Id);
            }
        }
        await SendAsync(answer).ConfigureAwait(false);
        return true;
    }

    private async Task PressAsync(DtmfDigit digit, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        Answer? answer;
        try
        {
            if (_current is not { } current)
                return;
            var index = digit is >= DtmfDigit.One and <= DtmfDigit.Nine ? (int)digit - 1 : -1;
            answer = Decide(current, index >= 0 && index < current.Offered.Length ? current.Offered[index] : null);
        }
        finally
        {
            _lock.Release();
        }
        await SendAsync(answer).ConfigureAwait(false);
    }

    // What the caller's answer does to the current request, under the lock: a choice answers it; unclear asks once more,
    // then denies.
    private Answer? Decide(Pending current, ChannelRequestChoice? choice)
    {
        if (choice is not null)
        {
            EndCurrentLocked();
            StartNextLocked();
            return new Answer(current, choice);
        }
        if (++current.Unclear < 2)
        {
            current.Restart();
            Prompt(current, NotUnderstood + " " + PromptText(current.Prompt, current.Offered, _offersKeys));
            return null;
        }
        return DenyLocked(current);
    }

    private Answer? DenyLocked(Pending current)
    {
        EndCurrentLocked();
        StartNextLocked();
        var deny = current.Offered.FirstOrDefault(static choice => choice.Kind == ChannelRequestChoiceKind.Deny);
        if (deny is null)
        {
            Announce(FollowUpNotice);
            return null;
        }
        return new Answer(current, deny);
    }

    private async Task SendAsync(Answer? answer)
    {
        if (answer is null)
            return;
        try
        {
            var result = await _channel.RespondAsync(
                    answer.Request.RequestId,
                    answer.Request.Prompt.CreateChoiceResponse(answer.Choice.Id),
                    _caller,
                    CancellationToken.None)
                .ConfigureAwait(false);
            if (!result.Accepted)
                _logger.LogDebug(
                    "Call {CallId}: the caller's answer to request {RequestId} was not taken ({Status}): it was answered elsewhere first.",
                    _call.Id, answer.Request.RequestId, result.Status);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning(exception, "Call {CallId}: answering request {RequestId} failed.", _call.Id, answer.Request.RequestId);
        }
    }

    private void StartNextLocked()
    {
        if (_current is not null || !_queue.TryDequeue(out var next))
            return;
        Volatile.Write(ref _current, next);
        Prompt(next, PromptText(next.Prompt, next.Offered, _offersKeys));
    }

    private void EndCurrentLocked()
    {
        _current?.Cancel();
        Volatile.Write(ref _current, null);
    }

    // Speaks the prompt, then gives the caller the time limit to answer; silence past it denies.
    private void Prompt(Pending pending, string text)
    {
        var token = pending.Token;
        Track(PromptAsync());

        async Task PromptAsync()
        {
            if (Volatile.Read(ref _announcer) is { } announcer)
                await announcer.AnnounceAsync(text, token).ConfigureAwait(false);
            await Task.Delay(_voice.ApprovalTimeout, _time, token).ConfigureAwait(false);
            Answer? answer;
            await _lock.WaitAsync(_stop.Token).ConfigureAwait(false);
            try
            {
                if (token.IsCancellationRequested || !ReferenceEquals(_current, pending))
                    return;
                answer = DenyLocked(pending);
            }
            finally
            {
                _lock.Release();
            }
            await SendAsync(answer).ConfigureAwait(false);
        }
    }

    private void Announce(string text)
    {
        if (Volatile.Read(ref _announcer) is { } announcer)
            Track(announcer.AnnounceAsync(text, _stop.Token));
    }

    private void Track(Task task)
    {
        lock (_work)
        {
            _work.RemoveAll(static done => done.IsCompleted);
            _work.Add(task);
        }
    }

    private async Task StopQuietlyAsync(ICallAnnouncer announcer)
    {
        try
        {
            await announcer.StopAnnouncementsAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogDebug(exception, "Call {CallId}: stopping the approval prompt failed.", _call.Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        Pending? current;
        Pending[] queued;
        await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            current = _current;
            queued = [.. _queue];
            _queue.Clear();
            EndCurrentLocked();
        }
        finally
        {
            _lock.Release();
        }
        current?.Dispose();
        foreach (var pending in queued)
            pending.Dispose();
        Task[] work;
        lock (_work)
            work = [.. _work];
        try
        {
            await Task.WhenAll(work).ConfigureAwait(false);
        }
        catch
        {
            // Ending with the call.
        }
        _stop.Dispose();
    }

    /// <summary>The prompt for a request: its reason, then each offered choice with its key and its word.</summary>
    internal static string PromptText(ChannelRequestPrompt prompt, IReadOnlyList<ChannelRequestChoice> offered, bool offerKeys)
    {
        var text = new StringBuilder();
        text.Append(string.IsNullOrWhiteSpace(prompt.Text)
            ? $"I need your permission to use {prompt.Title}."
            : EndSentence(prompt.Text.Trim()));
        var approveWord = false;
        var denyWord = false;
        for (var i = 0; i < offered.Count; i++)
        {
            var choice = offered[i];
            string? word = null;
            if (choice.Kind == ChannelRequestChoiceKind.Approve && !approveWord)
            {
                approveWord = true;
                word = "yes";
            }
            else if (choice.Kind == ChannelRequestChoiceKind.Deny && !denyWord)
            {
                denyWord = true;
                word = "no";
            }
            var label = choice.Label.Trim().ToLowerInvariant();
            text.Append(' ');
            text.Append((offerKeys, word) switch
            {
                (true, not null) => $"Press {i + 1} or say {word} to {label}.",
                (true, null) => $"Press {i + 1} or say {label}.",
                (false, not null) => $"Say {word} to {label}.",
                _ => $"Say {label}."
            });
        }
        return text.ToString();
    }

    /// <summary>
    /// The choice the caller's words pick: a choice's label, its number, or a yes or no word for the first approve or deny
    /// choice. Null when unclear, including words for both.
    /// </summary>
    internal static ChannelRequestChoice? Match(string text, IReadOnlyList<ChannelRequestChoice> offered)
    {
        var said = Normalize(text);
        if (said.Length == 0)
            return null;
        var padded = " " + said + " ";

        ChannelRequestChoice? labelled = null;
        var labelLength = 0;
        var tie = false;
        foreach (var choice in offered)
        {
            var label = Normalize(choice.Label);
            if (label.Length == 0 || !padded.Contains(" " + label + " ", StringComparison.Ordinal))
                continue;
            if (label.Length > labelLength)
            {
                labelled = choice;
                labelLength = label.Length;
                tie = false;
            }
            else if (label.Length == labelLength)
            {
                tie = true;
            }
        }
        // A label that is a single yes or no word ("Allow", "Deny") is matched with the words below.
        if (labelled is not null && !tie && (labelLength > 0 && Normalize(labelled.Label).Contains(' ', StringComparison.Ordinal)))
            return labelled;

        if (UnsurePhrases.Any(phrase => padded.Contains(" " + phrase + " ", StringComparison.Ordinal)))
            return null;
        var words = said.Split(' ');
        if (words.Length == 1)
        {
            var number = Array.IndexOf(Numbers, words[0]) is var n and >= 0 ? n : int.TryParse(words[0], out var d) ? d - 1 : -1;
            if (number >= 0 && number < offered.Count)
                return offered[number];
        }

        var yes = words.Any(YesWords.Contains) || YesPhrases.Any(phrase => padded.Contains(" " + phrase + " ", StringComparison.Ordinal));
        var no = words.Any(NoWords.Contains) || NoPhrases.Any(phrase => padded.Contains(" " + phrase + " ", StringComparison.Ordinal));
        if (yes == no)
            return labelled is not null && !tie ? labelled : null;
        var kind = yes ? ChannelRequestChoiceKind.Approve : ChannelRequestChoiceKind.Deny;
        return offered.FirstOrDefault(choice => choice.Kind == kind);
    }

    private static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var space = true;
        foreach (var c in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(c))
            {
                builder.Append(c);
                space = false;
            }
            else if (!space)
            {
                builder.Append(' ');
                space = true;
            }
        }
        return builder.ToString().TrimEnd();
    }

    private static string EndSentence(string text) =>
        text.Length > 0 && text[^1] is '.' or '?' or '!' ? text : text + ".";

    private sealed record Answer(Pending Request, ChannelRequestChoice Choice);

    private sealed class Pending(string requestId, ChannelRequestPrompt prompt, ChannelRequestChoice[] offered) : IDisposable
    {
        private CancellationTokenSource _prompting = new();

        public string RequestId { get; } = requestId;

        public ChannelRequestPrompt Prompt { get; } = prompt;

        public ChannelRequestChoice[] Offered { get; } = offered;

        public int Unclear { get; set; }

        /// <summary>Cancelled when the request is no longer asked, or asked again.</summary>
        public CancellationToken Token => _prompting.Token;

        public void Restart()
        {
            var old = _prompting;
            _prompting = new CancellationTokenSource();
            old.Cancel();
        }

        public void Cancel() => _prompting.Cancel();

        public void Dispose() => _prompting.Dispose();
    }
}
