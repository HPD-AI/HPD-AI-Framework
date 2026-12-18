namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Splits one message's streamed text into pieces to synthesize (tracker item 5), following
/// <see cref="VoiceOutputSettings"/>: sentences or phrases, each released at its end mark with no minimum length (decision
/// D20 (d)), none longer than <see cref="VoiceOutputSettings.MaxChunkCharacters"/>, Markdown stripped. One instance per
/// message.
/// </summary>
/// <remarks>
/// A piece keeps where its text came from in the message, so what the caller heard of the spoken text can be told as
/// a part of the message's own text.
/// </remarks>
internal interface ISpeechChunker
{
    /// <summary>The message's text so far, as received.</summary>
    string Text { get; }

    /// <summary>Adds the next delta of the message's text and returns the pieces now complete.</summary>
    IReadOnlyList<SpeechChunk> Append(string delta);

    /// <summary>The message's text is complete: returns what is left.</summary>
    IReadOnlyList<SpeechChunk> Complete();

    /// <summary>
    /// Starts cutting again over <paramref name="text"/> from offset <paramref name="from"/>, numbering the next piece
    /// <paramref name="nextIndex"/>: the text before <paramref name="from"/> was already spoken, and the pieces cut after
    /// it are dropped. Used when the message's text is replaced before it is all spoken. Returns the pieces now complete;
    /// call <see cref="Complete"/> again when the text is whole.
    /// </summary>
    IReadOnlyList<SpeechChunk> Rewind(string text, int from, int nextIndex);
}

/// <summary>One piece of a message to synthesize.</summary>
/// <param name="Index">The piece's place in the message, from 0.</param>
/// <param name="Text">The text to speak, Markdown stripped and whitespace collapsed; never empty.</param>
/// <param name="SourceStart">Where the piece starts in the message's text.</param>
/// <param name="SourceEnd">Where it ends in the message's text (exclusive).</param>
/// <param name="SourceMap">For each character of <paramref name="Text"/>, its offset in the message's text.</param>
internal sealed record SpeechChunk(int Index, string Text, int SourceStart, int SourceEnd, IReadOnlyList<int> SourceMap);
