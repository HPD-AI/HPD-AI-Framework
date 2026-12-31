namespace HPD.ML.Text;

using System.Runtime.CompilerServices;
using System.Text;
using HPD.ML.NeuralNetworks;

/// <summary>Writing with a network from a text to a text.</summary>
public static class Writing
{
    extension(Module network)
    {
        /// <summary>
        /// What the network writes after the prompt, a part at a time, as a <see cref="Generator"/> picks its words.
        /// </summary>
        /// <param name="prompt">The text to go on from. It may not be empty.</param>
        /// <param name="tokenizer">The tokenizer the network was trained with.</param>
        /// <param name="options">How words are picked. It may ask for one answer only.</param>
        /// <param name="stop">The text ends before the first of these, which is not given.</param>
        /// <param name="cancellationToken">Stops with an <see cref="OperationCanceledException"/>.</param>
        /// <param name="placement">Which devices write together, as for a <see cref="Generator"/>; one if not given.</param>
        public IEnumerable<string> Write(
            string prompt, Tokenizer tokenizer, GenerationOptions? options = null, IReadOnlyList<string>? stop = null,
            CancellationToken cancellationToken = default, Placement? placement = null)
        {
            ArgumentNullException.ThrowIfNull(tokenizer);
            if (stop?.Any(string.IsNullOrEmpty) == true)
                throw new ArgumentException("A stop string may not be empty.", nameof(stop));
            var generator = new Generator(network, options, placement: placement);
            var words = generator.Run(tokenizer.Encode(prompt), cancellationToken);
            return Parts(words, tokenizer.Writer(), stop ?? []);
        }
    }

    // Text that may be the start of a stop string is held back until it is clear that it is not.
    private static IEnumerable<string> Parts(IEnumerable<int> words, Tokenizer.TokenWriter writer, IReadOnlyList<string> stop)
    {
        var held = new StringBuilder();
        // After the last word comes what the writer still holds, which a stop string is looked for in as well.
        foreach (string added in Written(words, writer))
        {
            held.Append(added);
            string text = held.ToString();
            var found = stop.Select(s => text.IndexOf(s, StringComparison.Ordinal)).Where(at => at >= 0).ToArray();
            if (found.Length > 0)
            {
                if (found.Min() > 0)
                    yield return text[..found.Min()];
                yield break;
            }

            int keep = stop.Count == 0 ? 0 : stop.Max(s => Started(text, s));
            if (text.Length > keep)
                yield return text[..^keep];
            held.Remove(0, text.Length - keep);
        }

        if (held.Length > 0)
            yield return held.ToString();
    }

    private static IEnumerable<string> Written(IEnumerable<int> words, Tokenizer.TokenWriter writer)
    {
        foreach (int word in words)
            yield return writer.Add(word);
        yield return writer.Finish();
    }

    // How many characters at the end of the text are the start of this stop string.
    private static int Started(string text, string stop)
    {
        for (int length = Math.Min(stop.Length - 1, text.Length); length > 0; length--)
            if (text.AsSpan(text.Length - length).SequenceEqual(stop.AsSpan(0, length)))
                return length;
        return 0;
    }
}
