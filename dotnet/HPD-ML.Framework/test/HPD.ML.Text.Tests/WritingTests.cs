namespace HPD.ML.Text.Tests;

using HPD.ML.NeuralNetworks;

/// <summary>From a text, through a network, to a text.</summary>
public class WritingTests
{
    private static Tokenizer Tokens
        => Tokenizer.Tiktoken(Path.Combine(AppContext.BaseDirectory, "BpeGold", "cl100k.tiktoken"), Split.Cl100k);

    // The choice is made once, on the network: writing with it needs no setting of its own.
    [Theory]
    [InlineData(WeightFormat.Int8)]
    [InlineData(WeightFormat.Int4)]
    public void AShrunkNetworkWrites_AsItsGeneratorDoes(WeightFormat format)
    {
        var tokens = Tokens;
        var network = new Gpt2(tokens.Count, 64, 8, 1, 2);
        var options = new GenerationOptions { MaxNewTokens = 12, Temperature = 1, Seed = 3 };
        const string prompt = "Hello there";
        new Step(x => [network.Forward(x[0])], training: false).Run(new Values([1], 1, 1));

        network.Shrink(format);

        var words = new Generator(network, options).Run(tokens.Encode(prompt)).ToArray();
        Assert.Equal(tokens.Decode(words), string.Concat(network.Write(prompt, tokens, options)));
    }

    [Fact]
    public void TheTextIsWhatTheWordsSay_AndEndsBeforeAStopString()
    {
        var tokens = Tokens;
        var network = new Gpt2(tokens.Count, 64, 8, 1, 2);
        var options = new GenerationOptions { MaxNewTokens = 12, Temperature = 1, Seed = 3 };
        const string prompt = "Hello there";

        var words = new Generator(network, options).Run(tokens.Encode(prompt)).ToArray();
        string whole = tokens.Decode(words);
        Assert.Equal(whole, string.Concat(network.Write(prompt, tokens, options)));

        // Two characters from the middle of what it writes, which the parts may split.
        string stop = whole.Substring(whole.Length / 2, 2);
        Assert.Equal(whole[..whole.IndexOf(stop, StringComparison.Ordinal)],
            string.Concat(network.Write(prompt, tokens, options, stop: [stop])));
        // A start of a stop string that never completes is given in the end.
        Assert.Equal(whole, string.Concat(network.Write(prompt, tokens, options, stop: [whole[^1..] + "\u0001"])));
    }
}

/// <summary>Where stop strings meet the parts in which text comes.</summary>
public class StopStringTests
{
    private static Tokenizer Tokens
        => Tokenizer.Tiktoken(Path.Combine(AppContext.BaseDirectory, "BpeGold", "cl100k.tiktoken"), Split.Cl100k);

    private static string Cut(IEnumerable<int> words, params string[] stop)
        => string.Concat((IEnumerable<string>)typeof(Writing)
            .GetMethod("Parts", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, [words, Tokens.Writer(), stop])!);

    private static int[] Each(string letters) => [.. letters.Select(letter => Tokens.Encode(letter.ToString()).Single())];

    [Fact]
    public void AStopString_IsFoundOverSeveralWords_AlsoWhereItBeginsAgainInItself()
    {
        Assert.Equal("x", Cut(Each("xstopy"), "stop"));
        Assert.Equal("a", Cut(Each("aaab"), "aab"));
        Assert.Equal("abab", Cut(Each("abababc"), "abc"));
        Assert.Equal("aaa", Cut(Each("aaa"), "aab"));
    }

    /// <summary>Bytes of a character that never came whole are given at the end, as a mark that a stop string may be.</summary>
    [Fact]
    public void AStopString_IsAlsoLookedForInWhatComesAtTheEnd()
    {
        var tokens = Tokens;
        int alone = Enumerable.Range(0, tokens.Count).First(id =>
        {
            try
            {
                // The first byte of a character of several: nothing comes of it until the text ends.
                var writer = tokens.Writer();
                return writer.Add(id) == "" && writer.Finish() == "\uFFFD";
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        });
        Assert.Equal("ab\uFFFD", Cut([.. Each("ab"), alone]));
        Assert.Equal("ab", Cut([.. Each("ab"), alone], "\uFFFD"));
    }
}
