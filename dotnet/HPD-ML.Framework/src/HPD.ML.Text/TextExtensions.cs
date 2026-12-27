namespace HPD.ML.Text;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public static class TextExtensions
{
    extension(ILearner)
    {
        /// <summary>
        /// Learns which words occur in a column, and turns each text into an <c>int[]</c> with the numbers of its words.
        /// </summary>
        /// <param name="column">Holds the texts.</param>
        /// <param name="max">
        /// How many different numbers there are, which is the size to give <c>Embedding</c>. 0 fills up short texts, 1 is
        /// a word that is not in the list, and the others are the most frequent words.
        /// </param>
        /// <param name="output">The new column.</param>
        public static ILearner Words(string column, int max, string output = "Words") => new WordsLearner(column, max, output);
    }

    extension(ITransform)
    {
        /// <summary>Turns each text into an <c>int[]</c>, with the word list of a published network.</summary>
        /// <param name="column">Holds the texts.</param>
        /// <param name="tokenizer">Such as <c>TextTokenizer.Bert("vocab.txt")</c>. It is saved in the model.</param>
        /// <param name="output">The new column.</param>
        public static ITransform Tokenize(string column, TextTokenizer tokenizer, string output = "Words")
            => new TokenizeTransform(column, tokenizer, output);
    }
}

/// <summary>Turns texts into numbers with a ready-made word list.</summary>
public sealed class TokenizeTransform : ITransform, IRequiresColumns
{
    public TokenizeTransform(string column, TextTokenizer tokenizer, string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        ArgumentNullException.ThrowIfNull(tokenizer);
        ArgumentException.ThrowIfNullOrEmpty(output);
        (Column, Tokenizer, Output) = (column, tokenizer, output);
    }

    public string Column { get; }
    public TextTokenizer Tokenizer { get; }
    public string Output { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(Column, ColumnKind.Text)];

    public ISchema GetOutputSchema(ISchema inputSchema) => TextColumn.OutputSchema(inputSchema, Output);

    public IDataHandle Apply(IDataHandle input) => TextColumn.Apply(input, Column, Output, Tokenizer.Read);
}

/// <summary>How models with texts are saved.</summary>
internal sealed class TextCodecs : IPackageCodecs
{
    public void AddTo(ICodecRegistry registry)
    {
        registry.AddTransform<WordsTransform>("hpd.ml.words", 1,
            (t, w) => { w.Write(t.Column); WriteWords(t.Words, w); w.Write(t.Output); },
            r => new(r.ReadString(), ReadWords(r), r.ReadString()));
        registry.AddParameters<WordList>("hpd.ml.word-list", 1, WriteWords, ReadWords);
        registry.AddTransform<TokenizeTransform>("hpd.ml.tokenize", 1,
            (t, w) =>
            {
                w.Write(t.Column);
                w.Write((int)t.Tokenizer.Source);
                w.Write(t.Tokenizer.LowerCase);
                w.Write(t.Tokenizer.Files.Length);
                foreach (byte[] file in t.Tokenizer.Files)
                {
                    w.Write(file.Length);
                    w.Write(file);
                }
                w.Write(t.Output);
            },
            r => new(r.ReadString(),
                TextTokenizer.Of((TextTokenizer.Kind)r.ReadInt32(), r.ReadBoolean(), Many(r, () => r.ReadBytes(Count(r)))),
                r.ReadString()));
    }

    private static void WriteWords(WordList list, BinaryWriter w)
    {
        w.Write(list.Words.Count);
        foreach (string word in list.Words)
            w.Write(word);
    }

    private static WordList ReadWords(BinaryReader r) => new(Many(r, r.ReadString));

    private static T[] Many<T>(BinaryReader r, Func<T> read)
    {
        var all = new T[Count(r)];
        for (int i = 0; i < all.Length; i++)
            all[i] = read();
        return all;
    }

    // Everything counted takes at least one byte, so a damaged file cannot ask for more memory than it is large.
    private static int Count(BinaryReader r)
        => r.ReadInt32() is >= 0 and var count && count <= r.BaseStream.Length - r.BaseStream.Position
            ? count
            : throw new InvalidDataException("The data is too short for what it says it holds.");
}
