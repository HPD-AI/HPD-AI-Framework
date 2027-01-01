namespace HPD.ML.Text;

using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

// Reading the files that published tokenizers come in.
internal sealed partial class BpeModel
{
    /// <summary>
    /// tiktoken's cl100k as it writes it. Only fancy-regex reads <c>{1,3}+</c> as tiktoken does: Oniguruma, which
    /// Hugging Face used before version 2.0 of its file, reads "up to three, any number of times".
    /// </summary>
    private const string Cl100kAsTiktoken =
        @"'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}+| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|\s+(?!\S)|\s";

    /// <summary>The known regular expressions, each written out as its publisher does, and the rule that does the same.</summary>
    private static readonly Dictionary<string, Split> Patterns = new(StringComparer.Ordinal)
    {
        // GPT-2 as released, and as tiktoken writes it.
        [@"'s|'t|'re|'ve|'m|'ll|'d| ?\p{L}+| ?\p{N}+| ?[^\s\p{L}\p{N}]+|\s+(?!\S)|\s+"] = Split.Gpt2,
        [@"'(?:[sdmt]|ll|ve|re)| ?\p{L}++| ?\p{N}++| ?[^\s\p{L}\p{N}]++|\s++$|\s+(?!\S)|\s"] = Split.Gpt2,
        [Cl100kAsTiktoken] = Split.Cl100k,
        [@"'(?i:[sdmt]|ll|ve|re)|[^\r\n\p{L}\p{N}]?+\p{L}++|\p{N}{1,3}| ?[^\s\p{L}\p{N}]++[\r\n]*+|\s++$|\s*[\r\n]|\s+(?!\S)|\s"] = Split.Cl100k,
        [@"[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]*[\p{Ll}\p{Lm}\p{Lo}\p{M}]+(?i:'s|'t|'re|'ve|'m|'ll|'d)?|[^\r\n\p{L}\p{N}]?[\p{Lu}\p{Lt}\p{Lm}\p{Lo}\p{M}]+[\p{Ll}\p{Lm}\p{Lo}\p{M}]*(?i:'s|'t|'re|'ve|'m|'ll|'d)?|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n/]*|\s*[\r\n]+|\s+(?!\S)|\s+"] = Split.O200k,
        [@"(?i:'s|'t|'re|'ve|'m|'ll|'d)|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}{1,3}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+"] = Split.Llama3
    };

    /// <summary>GPT-2 writes each byte as a letter that can be seen: this is the way back.</summary>
    private static readonly Dictionary<char, byte> Letters = LettersOfBytes();

    /// <summary>From a <c>.tiktoken</c> file: a base64 piece and its number in each line.</summary>
    /// <exception cref="ArgumentException">The file cannot be read, or its pieces are not made of two earlier ones.</exception>
    public static BpeModel FromTiktoken(byte[] file)
    {
        var entries = new List<(int Number, byte[] Piece)>();
        foreach (var (line, at) in Lines(file).Select((line, i) => (line, i + 1)))
        {
            if (line.Length == 0)
                continue;
            var space = line.IndexOf(' ');
            if (space < 0
                || !int.TryParse(line.AsSpan(space + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                || number >= NumberLimit)
                throw new ArgumentException($"Line {at} is not a piece and its number.");
            try
            {
                entries.Add((number, Convert.FromBase64String(line[..space])));
            }
            catch (FormatException error)
            {
                throw new ArgumentException($"Line {at} does not start with base64.", error);
            }
        }

        if (entries.Count == 0)
            throw new ArgumentException("There are no pieces in the file.");
        entries.Sort((a, b) => a.Number.CompareTo(b.Number));

        // Each piece is encoded with those before it, which shows the two it is made of.
        var pieces = new byte[]?[entries[^1].Number + 1];
        var byteNumbers = NoBytes();
        var pairs = new Dictionary<Pair, (int Rank, int Result)>();
        var merges = new List<(int, int, int)>();
        var parts = new List<int>();
        foreach (var (number, piece) in entries)
        {
            if (pieces[number] is not null)
                throw new ArgumentException($"The number {number} is given to two pieces.");
            if (piece.Length is 0 or > LengthLimit)
                throw new ArgumentException($"Piece {number} is {piece.Length} bytes long.");
            pieces[number] = piece;
            if (piece.Length == 1)
            {
                byteNumbers[piece[0]] = number;
                continue;
            }

            var count = 0;
            if (piece.All(value => byteNumbers[value] >= 0))
            {
                CollectionsMarshal.SetCount(parts, piece.Length);
                var span = CollectionsMarshal.AsSpan(parts);
                for (var i = 0; i < piece.Length; i++)
                    span[i] = byteNumbers[piece[i]];
                count = Merge(span, pairs);
            }
            if (count != 2)
                throw new ArgumentException($"Piece {number} is not made of two pieces that come before it.");
            pairs[new Pair(parts[0], parts[1])] = (merges.Count, number);
            merges.Add((parts[0], parts[1], number));
        }

        return new BpeModel(pieces, [.. merges]);
    }

    /// <summary>From GPT-2's two files. The markers are the pieces of the list written like <c>&lt;|endoftext|&gt;</c>.</summary>
    /// <exception cref="ArgumentException">The files cannot be read, or do not fit each other.</exception>
    public static (BpeModel Model, Dictionary<string, int> Markers) FromGpt2(byte[] vocabulary, byte[] merges)
        => Read("vocab.json", vocabulary, root =>
        {
            var numbers = Vocabulary(root);
            var pairs = new List<(string Left, string Right)>();
            foreach (var (line, i) in Lines(merges).Select((line, i) => (line, i)))
                if (line.Length > 0 && !(i == 0 && line.StartsWith("#version", StringComparison.Ordinal)))
                    pairs.Add(PairOf(line));

            // A piece that two others merge into is a piece of text, however it is written.
            var merged = pairs.Select(pair => pair.Left + pair.Right).ToHashSet(StringComparer.Ordinal);
            var markers = numbers
                .Where(entry => entry.Key.Length > 4 && entry.Key.StartsWith("<|", StringComparison.Ordinal)
                    && entry.Key.EndsWith("|>", StringComparison.Ordinal) && !merged.Contains(entry.Key))
                .ToDictionary(StringComparer.Ordinal);
            foreach (var marker in markers.Keys)
                numbers.Remove(marker);

            return (OfLetters(numbers, pairs), markers);
        });

    /// <summary>From a <c>tokenizer.json</c> of a byte-level BPE. Anything it cannot do exactly is refused.</summary>
    /// <remarks>
    /// The marks that a <c>post_processor</c> puts around a text, such as one for its start, are not added by
    /// <see cref="Encode"/>: they are markers, for the caller to add.
    /// </remarks>
    /// <exception cref="ArgumentException">The file cannot be read, or asks for something that is not done here.</exception>
    public static (BpeModel Model, Split Split, Dictionary<string, int> Markers) FromHuggingFace(byte[] json)
        => Read("tokenizer.json", json, root =>
        {
            var version = root.GetProperty("version").GetString();
            if (version is not ("1.0" or "2.0"))
                throw new ArgumentException($"The file has version {version}, which is not known.");
            var newer = version == "2.0";
            Known(root, "The file", "version", "truncation", "padding", "added_tokens", "normalizer", "pre_tokenizer",
                "post_processor", "decoder", "model", "role_to_token", "piece_normalizer");
            foreach (var name in (ReadOnlySpan<string>)["truncation", "padding", "normalizer", "piece_normalizer", "role_to_token"])
                if (Given(root, name, out _))
                    throw new ArgumentException($"The file has a {name}, which is not done here.");
            if (Given(root, "post_processor", out var after))
                CheckPostProcessor(after);

            var model = root.GetProperty("model");
            // Older files, GPT-2's published one among them, leave the type out: merges are what make it BPE.
            if (Given(model, "type", out var type) ? type.GetString() != "BPE" : !Given(model, "merges", out _))
                throw new ArgumentException("The model is not of type BPE.");
            Known(model, "The model", "type", "vocab", "merges", "dropout", "unk_token", "continuing_subword_prefix",
                "end_of_word_suffix", "fuse_unk", "byte_fallback", "ignore_merges", "byte_level");
            // Version 2.0 says here that it works on bytes; before, a ByteLevel step said so.
            var bytes = Given(model, "byte_level", out var level) && level.GetBoolean();
            if (bytes != newer)
                throw new ArgumentException(newer ? "The model does not work on bytes (byte_level)."
                    : "The model has byte_level, which belongs to a newer version of the file.");
            if (Given(model, "dropout", out var dropout) && dropout.GetDouble() != 0)
                throw new ArgumentException("The model has dropout, which is not done here.");
            foreach (var name in (ReadOnlySpan<string>)["continuing_subword_prefix", "end_of_word_suffix"])
                if (Given(model, name, out var affix) && affix.GetString() != "")
                    throw new ArgumentException($"The model has a {name}, which is not done here.");
            foreach (var name in (ReadOnlySpan<string>)["byte_fallback", "ignore_merges"])
                if (Given(model, name, out var flag) && flag.GetBoolean())
                    throw new ArgumentException($"The model has {name}, which is not done here.");

            var split = SplitOf(root.GetProperty("pre_tokenizer"), newer);
            var numbers = Vocabulary(model.GetProperty("vocab"));
            var pairs = new List<(string, string)>();
            foreach (var merge in model.GetProperty("merges").EnumerateArray())
                pairs.Add(merge.ValueKind == JsonValueKind.String ? PairOf(merge.GetString()!)
                    : merge.GetArrayLength() == 2 ? (merge[0].GetString()!, merge[1].GetString()!)
                    : throw new ArgumentException("A merge does not have two pieces."));

            var markers = Markers(root, numbers);
            var bpe = OfLetters(numbers, pairs);

            // With a piece for every byte nothing is ever unknown, so only without one would this matter.
            if (Given(model, "unk_token", out var unknown) && bpe._byteNumbers.Contains(-1))
                throw new ArgumentException($"The model has an unk_token ({unknown}) for bytes it has no piece for, "
                    + "which is not done here.");

            return (bpe, split, markers);
        });

    /// <summary>The added tokens, which are taken out of the pieces of text.</summary>
    private static Dictionary<string, int> Markers(JsonElement root, Dictionary<string, int> numbers)
    {
        var markers = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!Given(root, "added_tokens", out var added))
            return markers;

        foreach (var token in added.EnumerateArray())
        {
            Known(token, "An added token", "id", "content", "single_word", "lstrip", "rstrip", "normalized", "special", "control");
            var content = token.GetProperty("content").GetString()!;
            var number = token.GetProperty("id").GetInt32();
            if (!token.GetProperty("special").GetBoolean())
                throw new ArgumentException($"The added token {content} is not special, which is not done here.");
            foreach (var name in (ReadOnlySpan<string>)["single_word", "lstrip", "rstrip"])
                if (Given(token, name, out var flag) && flag.GetBoolean())
                    throw new ArgumentException($"The added token {content} has {name}, which is not done here.");
            if (number is < 0 or >= NumberLimit || !markers.TryAdd(content, number))
                throw new ArgumentException($"The added token {content} is listed twice or has a number out of range.");
            if (numbers.Remove(content, out var listed) && listed != number)
                throw new ArgumentException($"The added token {content} has the numbers {number} and {listed}.");
        }

        var taken = markers.Values.ToHashSet();
        if (taken.Count != markers.Count || numbers.Values.Any(taken.Contains))
            throw new ArgumentException("An added token has the number of another piece.");
        return markers;
    }

    private static Split SplitOf(JsonElement pre, bool newer)
    {
        var type = pre.GetProperty("type").GetString();
        if (type == "Sequence")
        {
            var steps = pre.GetProperty("pretokenizers");
            if (steps.GetArrayLength() == 1)
                return SplitOf(steps[0], newer);
            if (!newer && steps.GetArrayLength() == 2
                && steps[0].GetProperty("type").GetString() == "Split"
                && steps[1].GetProperty("type").GetString() == "ByteLevel")
            {
                if (CheckByteLevel(steps[1]))
                    throw new ArgumentException("The pre_tokenizer cuts twice: a Split, then ByteLevel with use_regex.");
                return SplitByPattern(steps[0], newer);
            }
        }

        if (!newer && type == "ByteLevel")
            return CheckByteLevel(pre)
                ? Split.Gpt2
                : throw new ArgumentException("The pre_tokenizer is ByteLevel without use_regex, which cuts nowhere. "
                    + "That is not done here.");
        if (newer && type == "Split")
            return SplitByPattern(pre, newer);

        throw new ArgumentException($"The pre_tokenizer ({type}) is not one that is done here.");
    }

    private static Split SplitByPattern(JsonElement split, bool newer)
    {
        Known(split, "The Split", "type", "pattern", "behavior", "invert");
        var pattern = split.GetProperty("pattern");
        if (!pattern.TryGetProperty("Regex", out var regex))
            throw new ArgumentException($"The Split has a pattern that is not known: {pattern}");

        var syntax = "oniguruma";
        if (newer)
        {
            Known(regex, "The Regex", "pattern", "syntax");
            syntax = regex.GetProperty("syntax").GetString();
            regex = regex.GetProperty("pattern");
            if (syntax is not ("oniguruma" or "fancy_regex"))
                throw new ArgumentException($"The Split has a pattern in the syntax {syntax}, which is not known.");
        }

        var written = regex.GetString()!;
        if (!Patterns.TryGetValue(written, out var rule))
            throw new ArgumentException($"The Split has a pattern that is not known: {written}");
        if (written == Cl100kAsTiktoken && syntax == "oniguruma")
            throw new ArgumentException("The Split has tiktoken's cl100k pattern, which Hugging Face reads differently "
                + "(runs of digits are not cut into threes). Use the .tiktoken file.");

        // The matches cover the whole text, so keeping each apart is the same as dropping all but them.
        var behavior = Given(split, "behavior", out var kept) ? kept.GetString() : "Isolated";
        var invert = Given(split, "invert", out var inverted) && inverted.GetBoolean();
        if (!(behavior == "Isolated" && !invert) && !(behavior == "Removed" && invert))
            throw new ArgumentException($"The Split has behavior {behavior} with invert {invert}, which is not done here.");
        return rule;
    }

    /// <summary>Returns whether this step also cuts, by GPT-2's rule.</summary>
    private static bool CheckByteLevel(JsonElement step)
    {
        Known(step, "ByteLevel", "type", "add_prefix_space", "trim_offsets", "use_regex");
        if (step.GetProperty("add_prefix_space").GetBoolean())
            throw new ArgumentException("ByteLevel has add_prefix_space, which is not done here.");
        return !Given(step, "use_regex", out var regex) || regex.GetBoolean();
    }

    /// <summary>Allows what only adds marks around a text or moves offsets.</summary>
    private static void CheckPostProcessor(JsonElement processor)
    {
        var type = processor.GetProperty("type").GetString();
        if (type == "Sequence")
            foreach (var step in processor.GetProperty("processors").EnumerateArray())
                CheckPostProcessor(step);
        else if (type is not ("ByteLevel" or "TemplateProcessing" or "RobertaProcessing" or "BertProcessing"))
            throw new ArgumentException($"The post_processor {type} is not known.");
    }

    private static BpeModel OfLetters(Dictionary<string, int> numbers, IReadOnlyList<(string Left, string Right)> pairs)
    {
        if (numbers.Count == 0)
            throw new ArgumentException("There are no pieces in the vocabulary.");

        var pieces = new byte[]?[numbers.Values.Max() + 1];
        foreach (var (written, number) in numbers)
        {
            var piece = new byte[written.Length];
            for (var i = 0; i < written.Length; i++)
                if (!Letters.TryGetValue(written[i], out piece[i]))
                    throw new ArgumentException($"The piece {written} has a letter that stands for no byte.");
            if (pieces[number] is not null)
                throw new ArgumentException($"The number {number} is given to two pieces.");
            pieces[number] = piece;
        }

        var merges = new (int, int, int)[pairs.Count];
        for (var i = 0; i < merges.Length; i++)
        {
            var (left, right) = pairs[i];
            merges[i] = (Of(left), Of(right), Of(left + right));
        }

        return new BpeModel(pieces, merges);

        int Of(string written)
            => numbers.TryGetValue(written, out var number)
                ? number
                : throw new ArgumentException($"A merge needs the piece {written}, which is not in the vocabulary.");
    }

    private static Dictionary<string, int> Vocabulary(JsonElement list)
    {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in list.EnumerateObject())
        {
            var number = entry.Value.GetInt32();
            if (number is < 0 or >= NumberLimit || !numbers.TryAdd(entry.Name, number))
                throw new ArgumentException($"The piece {entry.Name} is listed twice or has a number out of range.");
        }

        return numbers;
    }

    private static (string, string) PairOf(string line)
        => line.Split(' ') is [{ Length: > 0 } left, { Length: > 0 } right]
            ? (left, right)
            : throw new ArgumentException($"This merge is not two pieces with a space between them: {line}");

    private static T Read<T>(string name, byte[] file, Func<JsonElement, T> read)
    {
        try
        {
            var start = file.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            using var json = JsonDocument.Parse(file.AsMemory(start));
            return read(json.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException
            or FormatException)
        {
            throw new ArgumentException($"This is not a {name} that can be read: {error.Message}", error);
        }
    }

    /// <summary>Whether a setting is there and not null.</summary>
    private static bool Given(JsonElement of, string name, out JsonElement value)
        => of.TryGetProperty(name, out value) && value.ValueKind != JsonValueKind.Null;

    private static void Known(JsonElement of, string what, params ReadOnlySpan<string> names)
    {
        foreach (var property in of.EnumerateObject())
            if (!names.Contains(property.Name))
                throw new ArgumentException($"{what} has {property.Name}, which is not known.");
    }

    private static IEnumerable<string> Lines(byte[] file)
    {
        using var reader = new StreamReader(new MemoryStream(file), Encoding.UTF8);
        while (reader.ReadLine() is { } line)
            yield return line;
    }

    private static Dictionary<char, byte> LettersOfBytes()
    {
        var letters = new Dictionary<char, byte>(256);
        var others = 0;
        for (var value = 0; value < 256; value++)
        {
            var seen = value is >= '!' and <= '~' or >= 0xA1 and <= 0xAC or >= 0xAE;
            letters.Add((char)(seen ? value : 256 + others++), (byte)value);
        }

        return letters;
    }
}
