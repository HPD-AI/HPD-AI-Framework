namespace HPD.ML.Text;

/// <summary>What a tokenizer that is learned from texts is to be like.</summary>
public sealed record TokenizerOptions
{
    /// <summary>
    /// How many numbers there are, which is the size to give <c>Embedding</c>: the markers, the 256 bytes, and one for each
    /// merge. Texts with too little in them give fewer.
    /// </summary>
    public required int Size { get; init; }

    /// <summary>
    /// Markers such as <c>&lt;|end|&gt;</c>. They get the numbers from 0, in this order, so that a larger tokenizer keeps
    /// them. Put the one that fills up short texts first.
    /// </summary>
    public IReadOnlyList<string> Markers { get; init; } = [];

    /// <summary>
    /// How many of <see cref="Size"/> are phrase tokens, which can span words, such as <c> one of the</c>; 0 for none. They
    /// are learned after the others, and reach into at most four words. With them the trainer keeps 4 bytes for each piece
    /// of the texts, not only for each different one.
    /// </summary>
    public int PhraseTokens { get; init; }

    /// <summary>How texts are cut into pieces before merging.</summary>
    public Split Split { get; init; } = Split.Cl100k;

    /// <summary>
    /// The most threads that count pieces at once, for a machine that has other work; -1 for as many as there are cores. It
    /// changes no result, and is not saved.
    /// </summary>
    public int MaxDegreeOfParallelism { get; init; } = -1;
}

/// <summary>What a <see cref="TokenizerTrainer"/> is doing.</summary>
public enum TokenizerStage
{
    /// <summary>Reading texts and counting their pieces.</summary>
    Reading,

    /// <summary>Merging inside pieces.</summary>
    Merging,

    /// <summary>Merging across pieces, into phrase tokens.</summary>
    Phrases
}

/// <summary>How far a <see cref="TokenizerTrainer"/> is.</summary>
/// <param name="Stage">What is being done.</param>
/// <param name="Done">Texts read, or merges of this stage there are now.</param>
/// <param name="Total">The merges this stage is to have. 0 while reading, as it is not known how many texts come.</param>
/// <param name="PairCount">How often the pair that was just merged occurred. 0 while reading.</param>
public readonly record struct TokenizerProgress(TokenizerStage Stage, long Done, long Total, long PairCount);
