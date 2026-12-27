namespace HPD.ML.Text;

using System.Text;
using System.Text.Json;
using Microsoft.ML.Tokenizers;

/// <summary>
/// A ready-made way to cut texts into pieces, from the files that come with a published network. It keeps what is in
/// the files, so a saved model does not need them.
/// </summary>
public sealed class TextTokenizer
{
    // Saved as a number, so append new ones.
    internal enum Kind
    {
        Bert,
        SentencePiece,
        Bpe
    }

    private readonly Func<string, IReadOnlyList<int>> _read;

    private TextTokenizer(Kind source, bool lowerCase, byte[][] files)
    {
        (Source, LowerCase, Files) = (source, lowerCase, files);
        try
        {
            (_read, Count) = Open();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new ArgumentException(source == Kind.SentencePiece
                ? "This is not a SentencePiece file, or one without a piece for the start of a text, such as that of T5, which cannot be read yet. " + error.Message
                : $"This is not a word list for {source}: {error.Message}", error);
        }
    }

    internal Kind Source { get; }
    internal bool LowerCase { get; }
    internal byte[][] Files { get; }

    /// <summary>The number of different pieces, which is the size to give <c>Embedding</c>.</summary>
    public int Count { get; }

    /// <summary>For networks like BERT: a <c>vocab.txt</c> with one piece in each line.</summary>
    /// <param name="vocabulary">The file.</param>
    /// <param name="lowerCase">False for a "cased" network, for which <c>Apple</c> and <c>apple</c> are different.</param>
    public static TextTokenizer Bert(string vocabulary, bool lowerCase = true)
        => new(Kind.Bert, lowerCase, [File.ReadAllBytes(vocabulary)]);

    /// <summary>For networks like the first Llamas: a file such as <c>tokenizer.model</c>. That of T5 cannot be read yet.</summary>
    public static TextTokenizer SentencePiece(string model) => new(Kind.SentencePiece, false, [File.ReadAllBytes(model)]);

    /// <summary>For networks like GPT-2: a <c>vocab.json</c> and a <c>merges.txt</c>.</summary>
    public static TextTokenizer Bpe(string vocabulary, string merges)
        => new(Kind.Bpe, false, [File.ReadAllBytes(vocabulary), File.ReadAllBytes(merges)]);

    internal static TextTokenizer Of(Kind source, bool lowerCase, byte[][] files) => new(source, lowerCase, files);

    /// <summary>
    /// The numbers of the pieces of a text. <see cref="Bert"/> adds its marks for the start and the end, and
    /// <see cref="SentencePiece"/> that for the start.
    /// </summary>
    public int[] Read(string? text) => [.. _read(text ?? "")];

    private (Func<string, IReadOnlyList<int>>, int) Open()
    {
        switch (Source)
        {
            case Kind.Bert:
                var bert = BertTokenizer.Create(new MemoryStream(Files[0]), new BertOptions
                {
                    LowerCaseBeforeTokenization = LowerCase,
                    RemoveNonSpacingMarks = LowerCase // é is e, as in the "uncased" networks themselves
                });
                return (text =>
                {
                    if (LowerCase)
                        Accents.Check(text, whole: true);
                    return bert.EncodeToIds(OneLine(text), addSpecialTokens: true);
                }, Lines(Files[0]).Count());

            case Kind.SentencePiece:
                var sentences = SentencePieceTokenizer.Create(new MemoryStream(Files[0]));
                return (text => sentences.EncodeToIds(text), sentences.Vocabulary.Values.Max() + 1);

            case Kind.Bpe:
                var numbers = new Dictionary<string, int>();
                using (var json = JsonDocument.Parse(Files[0]))
                    foreach (var piece in json.RootElement.EnumerateObject())
                        numbers.Add(piece.Name, piece.Value.GetInt32());
                var pieces = BpeTokenizer.Create(new BpeOptions(numbers)
                {
                    Merges = [.. Lines(Files[1]).Where((line, i) => line.Length > 0 && !(i == 0 && line.StartsWith("#version")))],
                    ByteLevel = true,
                    PreTokenizer = RobertaPreTokenizer.Instance
                });
                return (text => pieces.EncodeToIds(text), numbers.Values.Max() + 1);

            default:
                throw new InvalidOperationException($"There is no kind {Source}.");
        }
    }

    /// <summary>The tokenizer drops tabs and ends of lines, which would join the words on both sides.</summary>
    private static string OneLine(string text)
        => text.AsSpan().ContainsAny("\t\r\n") ? text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ') : text;

    private static IEnumerable<string> Lines(byte[] file)
    {
        using var reader = new StreamReader(new MemoryStream(file), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
            yield return line;
    }
}
