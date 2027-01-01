namespace HPD.ML.Text;

using System.Buffers;
using System.Text;
using Microsoft.ML.Tokenizers;

/// <summary>
/// Turns text into the numbers of its pieces and back, from the files that come with a published network, or learned from
/// texts with <see cref="Train"/>. It keeps what is in the files, so a saved model does not need them.
/// </summary>
/// <remarks>
/// A tokenizer of byte pair encoding (<see cref="Gpt2"/>, <see cref="Tiktoken"/>, <see cref="HuggingFace"/>) never finds a
/// marker in a text: <c>&lt;|endoftext|&gt;</c> typed by a user is ordinary characters. Ask for a marker with
/// <see cref="Marker"/>. <see cref="Bert"/> and <see cref="SentencePiece"/> do what Microsoft.ML.Tokenizers does.
/// </remarks>
public sealed class Tokenizer
{
    // Saved as a number, so append new ones.
    internal enum Kind
    {
        Bpe,
        Bert,
        SentencePiece
    }

    private readonly Kind _kind;
    private readonly BpeModel? _bpe;
    private readonly Split _split;
    private readonly Dictionary<string, int> _markers;
    private readonly Dictionary<int, string> _markerTexts;
    private readonly Microsoft.ML.Tokenizers.Tokenizer? _other;
    private readonly byte[] _file = [];
    private readonly bool _lowerCase;

    private Tokenizer(BpeModel bpe, Split split, Dictionary<string, int> markers)
    {
        (_kind, _bpe, _split, _markers) = (Kind.Bpe, bpe, split, markers);
        _markerTexts = [];
        foreach (var (text, id) in markers)
            if (id < 0 || !bpe.Bytes(id).IsEmpty || !_markerTexts.TryAdd(id, text))
                throw new ArgumentException($"The marker {text} has the number {id}, which is below 0 or already taken.");
        Count = markers.Count == 0 ? bpe.Count : Math.Max(bpe.Count, markers.Values.Max() + 1);
    }

    private Tokenizer(Kind kind, byte[] file, bool lowerCase)
    {
        (_kind, _file, _lowerCase, _markers, _markerTexts) = (kind, file, lowerCase, [], []);
        if (kind == Kind.Bert)
        {
            _other = BertTokenizer.Create(new MemoryStream(file), new BertOptions
            {
                LowerCaseBeforeTokenization = lowerCase,
                RemoveNonSpacingMarks = lowerCase // é is e, as in the "uncased" networks themselves
            });
            Count = Lines(file).Count();
        }
        else
        {
            var sentences = SentencePieceTokenizer.Create(new MemoryStream(file));
            (_other, Count) = (sentences, sentences.Vocabulary.Values.Max() + 1);
        }
    }

    /// <summary>The number of different pieces and markers, which is the size to give <c>Embedding</c>.</summary>
    public int Count { get; }

    /// <summary>The markers, such as that for the end of a text, with their numbers.</summary>
    public IReadOnlyDictionary<string, int> Markers => _markers;

    /// <summary>For networks like GPT-2: a <c>vocab.json</c> and a <c>merges.txt</c>.</summary>
    public static Tokenizer Gpt2(string vocabulary, string merges)
    {
        byte[] list = File.ReadAllBytes(vocabulary), order = File.ReadAllBytes(merges);
        return Read("GPT-2's two files", () =>
        {
            var (model, markers) = BpeModel.FromGpt2(list, order);
            return new Tokenizer(model, Split.Gpt2, markers);
        });
    }

    /// <summary>For OpenAI's networks, Llama 3 and others: a <c>.tiktoken</c> file.</summary>
    /// <param name="file">The file.</param>
    /// <param name="split">How the network cuts texts, which the file does not say.</param>
    /// <param name="markers">The markers and their numbers, which the file does not hold either.</param>
    public static Tokenizer Tiktoken(string file, Split split, IReadOnlyDictionary<string, int>? markers = null)
    {
        byte[] bytes = File.ReadAllBytes(file);
        if (!Enum.IsDefined(split))
            throw new ArgumentOutOfRangeException(nameof(split));
        return Read("a tiktoken file", () => new Tokenizer(BpeModel.FromTiktoken(bytes), split, new(markers ?? new Dictionary<string, int>())));
    }

    /// <summary>A <c>tokenizer.json</c> of Hugging Face, if it is byte pair encoding over bytes.</summary>
    public static Tokenizer HuggingFace(string file)
    {
        byte[] bytes = File.ReadAllBytes(file);
        return Read("a tokenizer.json that can be read", () =>
        {
            var (model, split, markers) = BpeModel.FromHuggingFace(bytes);
            return new Tokenizer(model, split, markers);
        });
    }

    /// <summary>For networks like BERT: a <c>vocab.txt</c> with one piece in each line.</summary>
    /// <param name="vocabulary">The file.</param>
    /// <param name="lowerCase">False for a "cased" network, for which <c>Apple</c> and <c>apple</c> are different.</param>
    public static Tokenizer Bert(string vocabulary, bool lowerCase = true)
    {
        byte[] file = File.ReadAllBytes(vocabulary);
        return Read("a word list for BERT", () => new Tokenizer(Kind.Bert, file, lowerCase));
    }

    /// <summary>For networks like the first Llamas: a file such as <c>tokenizer.model</c>. That of T5 cannot be read yet.</summary>
    public static Tokenizer SentencePiece(string model)
    {
        byte[] file = File.ReadAllBytes(model);
        return Read("a SentencePiece file that can be read", () => new Tokenizer(Kind.SentencePiece, file, false));
    }

    /// <summary>
    /// Learns a tokenizer of byte pair encoding from texts. The same texts and options always give the same tokenizer,
    /// whatever the order of the texts and however many cores there are. To stop and go on later, or to grow it, use a
    /// <see cref="TokenizerTrainer"/>.
    /// </summary>
    /// <param name="texts">Read once, a part at a time, so they may be far larger than memory.</param>
    /// <param name="options">How large, with which markers, and how texts are cut.</param>
    /// <param name="progress">Told as the texts are read and after each merge.</param>
    /// <param name="cancellationToken">Stops with an <see cref="OperationCanceledException"/>.</param>
    public static Tokenizer Train(
        IEnumerable<string> texts, TokenizerOptions options, IProgress<TokenizerProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var trainer = new TokenizerTrainer(options);
        trainer.Add(texts, progress, cancellationToken);
        return trainer.Train(progress, cancellationToken);
    }

    internal static Tokenizer Trained(BpeModel model, Split split, Dictionary<string, int> markers) => new(model, split, markers);

    /// <summary>The merges of byte pair encoding, for tests.</summary>
    internal BpeModel? Bpe => _bpe;

    /// <summary>The number of a marker.</summary>
    public int Marker(string marker)
        => _markers.TryGetValue(marker, out int id)
            ? id
            : throw new ArgumentException($"There is no marker {marker}. There are: {string.Join(", ", _markers.Keys)}.");

    /// <summary>
    /// The numbers of the pieces of a text. <see cref="Bert"/> adds its marks for the start and the end, and
    /// <see cref="SentencePiece"/> that for the start.
    /// </summary>
    public int[] Encode(string? text)
    {
        text ??= "";
        if (_kind == Kind.Bert)
        {
            if (_lowerCase)
                Accents.Check(text, whole: true);
            return [.. ((BertTokenizer)_other!).EncodeToIds(OneLine(text), addSpecialTokens: true)];
        }
        if (_kind == Kind.SentencePiece)
            return [.. _other!.EncodeToIds(text)];

        var pieces = new List<Range>();
        Splitter.Cut(text, _split, pieces);
        var ids = new List<int>(pieces.Count);
        byte[] bytes = ArrayPool<byte>.Shared.Rent(256);
        foreach (var range in pieces)
        {
            var piece = text.AsSpan(range);
            int most = Encoding.UTF8.GetMaxByteCount(piece.Length);
            if (most > bytes.Length)
            {
                ArrayPool<byte>.Shared.Return(bytes);
                bytes = ArrayPool<byte>.Shared.Rent(most);
            }
            _bpe!.Encode(bytes.AsSpan(0, Encoding.UTF8.GetBytes(piece, bytes)), ids);
        }
        ArrayPool<byte>.Shared.Return(bytes);
        _bpe!.Join(ids);
        return [.. ids];
    }

    /// <summary>The text of these numbers. Markers are written out.</summary>
    public string Decode(IEnumerable<int> ids)
    {
        ArgumentNullException.ThrowIfNull(ids);
        if (_kind != Kind.Bpe)
            return _other!.Decode(ids) ?? "";

        var writer = Writer();
        var text = new StringBuilder();
        foreach (int id in ids)
            text.Append(writer.Add(id));
        return text.Append(writer.Finish()).ToString();
    }

    /// <summary>Turns numbers into text one at a time, as a network writes them. One for each text being written.</summary>
    public TokenWriter Writer() => new(this);

    internal void Save(BinaryWriter writer)
    {
        writer.Write((int)_kind);
        if (_kind != Kind.Bpe)
        {
            writer.Write(_lowerCase);
            writer.Write(_file.Length);
            writer.Write(_file);
            return;
        }

        writer.Write((int)_split);
        writer.Write(_markers.Count);
        foreach (var (text, id) in _markers.OrderBy(m => m.Value))
        {
            writer.Write(text);
            writer.Write(id);
        }
        _bpe!.Save(writer);
    }

    internal static Tokenizer Load(BinaryReader reader)
    {
        var kind = (Kind)reader.ReadInt32();
        if (kind is Kind.Bert or Kind.SentencePiece)
        {
            bool lowerCase = reader.ReadBoolean();
            int length = reader.ReadInt32();
            byte[] file = length >= 0 && length <= reader.BaseStream.Length - reader.BaseStream.Position
                ? reader.ReadBytes(length)
                : throw new InvalidDataException("The tokenizer's file is cut off.");
            return new(kind, file, lowerCase);
        }
        if (kind != Kind.Bpe)
            throw new InvalidDataException($"There is no tokenizer of kind {(int)kind}.");

        var split = (Split)reader.ReadInt32();
        int count = reader.ReadInt32();
        if (!Enum.IsDefined(split) || count < 0 || count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("The tokenizer's split rule or markers are damaged.");
        var markers = new Dictionary<string, int>();
        for (int i = 0; i < count; i++)
            markers.Add(reader.ReadString(), reader.ReadInt32());
        return new(BpeModel.Load(reader), split, markers);
    }

    private static Tokenizer Read(string what, Func<Tokenizer> open)
    {
        try
        {
            return open();
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new ArgumentException($"This is not {what}: {error.Message}", error);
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

    /// <summary>Turns numbers into text one at a time. From <see cref="Writer"/>.</summary>
    public sealed class TokenWriter
    {
        private readonly Tokenizer _tokenizer;

        // Keeps the bytes of a character that is not yet whole.
        private readonly Decoder _utf8 = Encoding.UTF8.GetDecoder();

        // For BERT and SentencePiece, which only turn a whole list into text.
        private readonly List<int> _ids = [];
        private string _given = "";

        internal TokenWriter(Tokenizer tokenizer) => _tokenizer = tokenizer;

        /// <summary>The text that this number adds. It is empty while a character is only half there.</summary>
        public string Add(int id)
        {
            if (_tokenizer._kind != Kind.Bpe)
            {
                _ids.Add(id);
                return New(_tokenizer.Decode(_ids).TrimEnd('\uFFFD'));
            }

            if (_tokenizer._markerTexts.TryGetValue(id, out var marker))
                return Flush() + marker;
            var bytes = id >= 0 && id < _tokenizer._bpe!.Count ? _tokenizer._bpe.Bytes(id) : [];
            if (bytes.IsEmpty)
                throw new ArgumentOutOfRangeException(nameof(id), id, "No piece has this number.");
            char[] text = new char[_utf8.GetCharCount(bytes, flush: false)];
            _utf8.GetChars(bytes, text, flush: false);
            return new(text);
        }

        /// <summary>What is left at the end of a text: U+FFFD for a character that never got whole.</summary>
        public string Finish() => _tokenizer._kind == Kind.Bpe ? Flush() : New(_tokenizer.Decode(_ids));

        private string Flush()
        {
            char[] text = new char[_utf8.GetCharCount([], flush: true)];
            _utf8.GetChars([], text, flush: true);
            return new(text);
        }

        private string New(string all)
        {
            if (!all.StartsWith(_given, StringComparison.Ordinal))
                return "";
            string added = all[_given.Length..];
            _given = all;
            return added;
        }
    }
}
