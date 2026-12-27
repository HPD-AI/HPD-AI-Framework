namespace HPD.ML.Text.Tests;

using HPD.ML.NeuralNetworks;

/// <summary>From a text, through a network, to a text.</summary>
public class WritingTests
{
    private static Tokenizer Tokens
        => Tokenizer.Tiktoken(Path.Combine(AppContext.BaseDirectory, "BpeGold", "cl100k.tiktoken"), Split.Cl100k);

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
