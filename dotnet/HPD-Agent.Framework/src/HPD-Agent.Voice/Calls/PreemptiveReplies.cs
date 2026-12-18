using System.Text;
using HPD.Agent.Channels;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice;

/// <summary>
/// A call's preemptive replies (decision D20 (b), <see cref="VoicePreemptiveSettings"/>), modelled on LiveKit's preemptive
/// generation: when the speech-to-text commits the caller's words before the end of the turn is confirmed, the reply to
/// them is prepared at once (<see cref="AgentChannel.PrepareReplyAsync"/>: held, unspoken, unrecorded). Words that change
/// the turn's text withdraw it, and the next commit prepares another, up to <see cref="VoicePreemptiveSettings.MaxAttempts"/>
/// per turn and only while the caller has spoken at most <see cref="VoicePreemptiveSettings.MaxSpeechDuration"/>. At the end
/// of the turn the prepared reply is kept for the turn to adopt when the turn's text matches it (normalized: case,
/// punctuation and spacing ignored), and withdrawn otherwise. One instance per call; used by the turn loop only.
/// </summary>
internal sealed class PreemptiveReplies(
    AgentChannel channel,
    ChannelParticipant caller,
    VoicePreemptiveSettings config,
    ILogger logger,
    string callId,
    TimeProvider time) : IAsyncDisposable
{
    private static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(1);

    private Task<ChannelReplyPreparation?>? _current;
    private string? _currentText;
    private long _currentAt;
    private int _attempts;

    /// <summary>How many the current caller turn started.</summary>
    public int Attempts => _attempts;

    /// <summary>
    /// The turn's text changed (<paramref name="text"/>): a prepared reply to other words is withdrawn. On a commit's final
    /// (<paramref name="committed"/>) with the call quiet (<paramref name="canStart"/>) and the turn short enough, another
    /// is prepared, unless the words end in a hesitation.
    /// </summary>
    public void OnTurnText(string? messageId, string text, bool committed, bool canStart, TimeSpan spoken)
    {
        if (!config.Enabled)
            return;
        if (_current is not null && !Matches(_currentText, text))
            Withdraw();
        // Words ending in a hesitation ("Yeah, um") are a turn the caller has not finished (the reducer waits twice as long
        // for it), so nothing is prepared for them.
        if (!committed || !canStart || _current is not null || messageId is null || text.Length == 0 ||
            _attempts >= config.MaxAttempts || spoken > config.MaxSpeechDuration ||
            HPD.Agent.Voice.Pipeline.Turns.Fillers.EndsWithFiller(text))
            return;
        _attempts++;
        _currentText = text;
        _currentAt = time.GetTimestamp();
        _current = PrepareAsync(new ChannelInput { Sender = caller, Text = text, MessageId = messageId });
    }

    /// <summary>
    /// The turn is about to be sent with <paramref name="text"/>: the prepared reply, kept for the turn to adopt when it
    /// answers the same words; otherwise it is withdrawn and null is returned. Waits briefly for one still being prepared.
    /// </summary>
    public async ValueTask<PreparedReply?> TakeForSendAsync(string text, CancellationToken cancellationToken)
    {
        var current = _current;
        var currentText = _currentText;
        var currentAt = _currentAt;
        _current = null;
        _currentText = null;
        if (current is null)
            return null;
        ChannelReplyPreparation? preparation;
        try
        {
            preparation = await current.WaitAsync(ReadyWait, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _ = WithdrawWhenReadyAsync(current);
            return null;
        }
        if (preparation is null)
            return null;
        if (Matches(currentText, text) && !preparation.Outcome.IsCompleted)
            return new PreparedReply(preparation, currentAt);
        await preparation.DisposeAsync().ConfigureAwait(false);
        return null;
    }

    /// <summary>The caller's turn was sent or let go: the next turn starts counting again.</summary>
    public void Reset()
    {
        Withdraw();
        _attempts = 0;
    }

    public ValueTask DisposeAsync()
    {
        Withdraw();
        return ValueTask.CompletedTask;
    }

    private void Withdraw()
    {
        if (_current is { } current)
            _ = WithdrawWhenReadyAsync(current);
        _current = null;
        _currentText = null;
    }

    private static async Task WithdrawWhenReadyAsync(Task<ChannelReplyPreparation?> preparing)
    {
        try
        {
            if (await preparing.ConfigureAwait(false) is { } preparation)
                await preparation.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Preparing failed: nothing is held.
        }
    }

    private async Task<ChannelReplyPreparation?> PrepareAsync(ChannelInput input)
    {
        try
        {
            return await channel.PrepareReplyAsync(input, config.Timeout).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogDebug(exception, "Call {CallId}: preparing a preemptive reply failed.", callId);
            return null;
        }
    }

    /// <summary>Whether two transcripts say the same words: case, punctuation and spacing ignored.</summary>
    internal static bool Matches(string? a, string? b) =>
        string.Equals(Normalize(a), Normalize(b), StringComparison.Ordinal);

    internal static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;
        var builder = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text.Normalize(NormalizationForm.FormC))
        {
            if (char.IsLetterOrDigit(c))
            {
                if (space && builder.Length > 0)
                    builder.Append(' ');
                space = false;
                builder.Append(char.ToLowerInvariant(c));
            }
            else
            {
                space = true;
            }
        }
        return builder.ToString();
    }
}

/// <summary>A preemptive reply kept for the turn, and when (on the call's clock) it was started.</summary>
internal sealed record PreparedReply(ChannelReplyPreparation Preparation, long StartedAt);
