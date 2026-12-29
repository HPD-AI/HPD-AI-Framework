namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Changes the scores of all words before the next one is picked: lower ones are less likely, and
/// <see cref="float.NegativeInfinity"/> rules a word out. A <see cref="Generator"/> runs its filters one after another.
/// </summary>
/// <remarks>
/// A filter is used for every answer and every word, possibly by several threads at once, so it should keep nothing
/// from one call to the next: all it needs about the text is in the <see cref="TokenContext"/>.
/// </remarks>
public interface ITokenFilter
{
    /// <summary>Changes the scores, in place.</summary>
    /// <param name="scores">One score for each word, which is its index.</param>
    /// <param name="context">The text so far.</param>
    void Apply(Span<float> scores, in TokenContext context);
}

/// <summary>What an <see cref="ITokenFilter"/> knows about the answer whose next word is being picked.</summary>
public readonly ref struct TokenContext
{
    private readonly ulong _draw;

    /// <param name="tokens">The prompt, and then the new words so far.</param>
    /// <param name="promptLength">How many of them are the prompt.</param>
    /// <param name="mostNewTokens">How many new words there can be at most, or null if nothing limits it.</param>
    /// <param name="seed">The seed of <see cref="Random"/>.</param>
    /// <param name="answer">Which answer to the prompt this is, from 0.</param>
    public TokenContext(ReadOnlySpan<int> tokens, int promptLength, int? mostNewTokens = null, int seed = 0, int answer = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(promptLength);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(promptLength, tokens.Length);
        Tokens = tokens;
        PromptLength = promptLength;
        MostNewTokens = mostNewTokens;
        _draw = SeededRandom.Draw(seed, (ulong)(tokens.Length - promptLength), (ulong)answer);
    }

    /// <summary>The prompt, and then the new words so far.</summary>
    public ReadOnlySpan<int> Tokens { get; }

    /// <summary>How many of <see cref="Tokens"/> are the prompt.</summary>
    public int PromptLength { get; }

    /// <summary>How many new words there are so far, so 0 while the first is being picked.</summary>
    public int NewTokens => Tokens.Length - PromptLength;

    /// <summary>How many new words there can be at most, or null if nothing limits it.</summary>
    public int? MostNewTokens { get; }

    /// <summary>
    /// A random number from 0 to below 1. It is computed from the seed, the answer, how many new words there are and
    /// <paramref name="which"/>, so asking again gives the same one.
    /// </summary>
    /// <param name="which">Which of the numbers of this word, from 0.</param>
    public float Random(int which = 0) => SeededRandom.Uniform(_draw, (ulong)which + 1);

    /// <summary>The number that picks the word, which no filter is given.</summary>
    internal float Pick => SeededRandom.Uniform(_draw, 0);
}
