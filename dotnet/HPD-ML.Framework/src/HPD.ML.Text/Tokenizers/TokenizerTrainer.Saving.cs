namespace HPD.ML.Text;

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

// The saved trainer: a name and version, the options, the pieces and counts, the texts as pieces, the merges of both stages,
// and the SHA-256 of all that.
public sealed partial class TokenizerTrainer
{
    private static ReadOnlySpan<byte> Header => "HPDTOKTR\u0001"u8;

    /// <summary>
    /// Writes all that is needed to go on: also after training was stopped. The file is replaced only once the new one is
    /// whole. It holds every different piece of the texts, so treat it as you treat the texts.
    /// </summary>
    public void Save(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        Usable();
        var full = Path.GetFullPath(path);
        var unfinished = $"{full}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(unfinished, FileMode.CreateNew, FileAccess.ReadWrite))
            {
                using (var writer = new BinaryWriter(file, Encoding.UTF8, leaveOpen: true))
                    Write(writer);
                file.Position = 0;
                var sum = SHA256.HashData(file);
                file.Write(sum);
                file.Flush(flushToDisk: true);
            }

            File.Move(unfinished, full, overwrite: true);
        }
        finally
        {
            File.Delete(unfinished); // nothing is there once it was moved
        }
    }

    /// <summary>Reads what <see cref="Save"/> wrote. A file that is not whole and unchanged is refused.</summary>
    /// <param name="path">The file.</param>
    /// <param name="maxDegreeOfParallelism">As <see cref="TokenizerOptions.MaxDegreeOfParallelism"/>.</param>
    /// <exception cref="InvalidDataException">The file is damaged, cut short or not a saved trainer.</exception>
    public static TokenizerTrainer Load(string path, int maxDegreeOfParallelism = -1)
    {
        if (maxDegreeOfParallelism is 0 or < -1)
            throw new ArgumentOutOfRangeException(nameof(maxDegreeOfParallelism));
        using var file = File.OpenRead(path);
        CheckSum(file);
        using var reader = new BinaryReader(file, Encoding.UTF8);
        try
        {
            var trainer = Read(reader, maxDegreeOfParallelism);
            return file.Position == file.Length - SHA256.HashSizeInBytes
                ? trainer
                : throw new InvalidDataException("The saved trainer holds more than it says.");
        }
        catch (Exception error) when (error is EndOfStreamException or FormatException or ArgumentException)
        {
            throw new InvalidDataException("The saved trainer is damaged. " + error.Message, error);
        }
    }

    // Before anything is read into a trainer.
    private static void CheckSum(FileStream file)
    {
        var length = file.Length - SHA256.HashSizeInBytes;
        Span<byte> header = stackalloc byte[Header.Length];
        if (length < header.Length || file.ReadAtLeast(header, header.Length, false) < header.Length
            || !header.SequenceEqual(Header))
            throw new InvalidDataException("This is not a saved tokenizer trainer of a known version.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        file.Position = 0;
        for (var left = length; left > 0;)
        {
            var read = file.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
            if (read == 0)
                throw new InvalidDataException("The saved trainer is cut short.");
            hash.AppendData(buffer, 0, read);
            left -= read;
        }

        Span<byte> sum = stackalloc byte[SHA256.HashSizeInBytes];
        file.ReadExactly(sum);
        if (!sum.SequenceEqual(hash.GetHashAndReset()))
            throw new InvalidDataException("The saved trainer is cut short or changed: its checksum does not fit.");
        file.Position = header.Length;
    }

    private void Write(BinaryWriter writer)
    {
        writer.Write(Header);
        writer.Write(Options.Size);
        writer.Write(Options.PhraseTokens);
        writer.Write((int)Options.Split);
        writer.Write(Options.Markers.Count);
        foreach (var marker in Options.Markers)
            writer.Write(marker);
        writer.Write(_trained);

        writer.Write(_pieces.Pieces.Count);
        for (var i = 0; i < _pieces.Pieces.Count; i++)
        {
            var piece = _pieces.Pieces[i].AsSpan();
            writer.Write7BitEncodedInt(piece.Length);
            writer.Write(piece);
            writer.Write7BitEncodedInt64(_pieces.Counts[i]);
        }

        writer.Write(_texts.Count);
        foreach (var sequence in _texts)
        {
            writer.Write(sequence.Length);
            if (BitConverter.IsLittleEndian)
                writer.Write(MemoryMarshal.AsBytes(sequence.AsSpan()));
            else
                foreach (var word in sequence)
                    writer.Write(word);
        }

        WriteMerges(writer, _merges);
        writer.Write(_phraseBase);
        WriteMerges(writer, _phraseMerges);

        static void WriteMerges(BinaryWriter writer, List<(int Left, int Right)> merges)
        {
            writer.Write(merges.Count);
            foreach (var (left, right) in merges)
            {
                writer.Write7BitEncodedInt(left);
                writer.Write7BitEncodedInt(right);
            }
        }
    }

    private static TokenizerTrainer Read(BinaryReader reader, int parallelism)
    {
        int size = reader.ReadInt32(), phraseTokens = reader.ReadInt32();
        var split = (Split)reader.ReadInt32();
        var markers = new string[Count(1)];
        for (var i = 0; i < markers.Length; i++)
            markers[i] = reader.ReadString();
        var trainer = new TokenizerTrainer(new TokenizerOptions
        {
            Size = size,
            PhraseTokens = phraseTokens,
            Split = split,
            Markers = markers,
            MaxDegreeOfParallelism = parallelism
        });
        trainer._trained = reader.ReadBoolean();

        var pieces = Count(3);
        var buffer = new byte[256];
        for (var i = 0; i < pieces; i++)
        {
            var length = reader.Read7BitEncodedInt();
            Require(length > 0 && length <= Left(), "the length of a piece");
            if (length > buffer.Length)
                buffer = new byte[Math.Max(length, 2 * buffer.Length)];
            reader.BaseStream.ReadExactly(buffer, 0, length);
            var count = reader.Read7BitEncodedInt64();
            Require(count > 0 && trainer._pieces.Add(buffer.AsSpan(0, length), count) == i, "a piece or its count");
        }

        for (var left = Count(4); left > 0; left--)
        {
            var sequence = new int[Count(4)];
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(sequence.AsSpan()));
            if (!BitConverter.IsLittleEndian)
                BinaryPrimitives.ReverseEndianness(sequence, sequence);
            foreach (var word in sequence)
                Require(word >= EndOfText && word < pieces, "a piece of a text");
            Require(sequence.Length == 0 || sequence[^1] == EndOfText, "the end of a text");
            trainer._texts.Add(sequence);
        }

        // The lengths of the tokens of the first stage, which the phrase tokens are made of.
        var stage1 = new List<int>();
        ReadMerges(trainer._merges, trainer.FirstMerge);
        trainer._phraseBase = reader.ReadInt32();
        Require(trainer._phraseBase >= 0 && trainer._phraseBase <= trainer._merges.Count, "the base of the phrase tokens");
        ReadMerges(trainer._phraseMerges, trainer.FirstMerge + trainer._phraseBase);
        return trainer;

        void ReadMerges(List<(int, int)> merges, int firstNumber)
        {
            var count = Count(2);
            Require(count <= BpeModel.NumberLimit - firstNumber, "the number of merges");
            var seen = new HashSet<(int, int)>(count);
            // So that a made-up file cannot ask for tokens that double in length again and again.
            var lengths = new List<int>();
            var first = merges == trainer._merges;
            for (var rank = 0; rank < count; rank++)
            {
                int left = reader.Read7BitEncodedInt(), right = reader.Read7BitEncodedInt();
                Require(IsToken(left) && IsToken(right) && seen.Add((left, right)), "a merge");
                var length = Length(left) + Length(right);
                Require(length <= BpeModel.LengthLimit, "the length of a token");
                lengths.Add(length);
                if (first)
                    stage1.Add(length);
                merges.Add((left, right));

                bool IsToken(int number) => number >= trainer.FirstByte && number < firstNumber + rank;

                int Length(int number)
                    => number < trainer.FirstMerge ? 1
                        : number < firstNumber ? stage1[number - trainer.FirstMerge]
                        : lengths[number - firstNumber];
            }
        }

        // Everything counted takes at least so many bytes, so a damaged file cannot ask for much memory.
        int Count(int each)
        {
            var count = reader.ReadInt32();
            Require(count >= 0 && count <= Left() / each, "a count");
            return count;
        }

        long Left() => reader.BaseStream.Length - reader.BaseStream.Position;

        static void Require(bool holds, string what)
        {
            if (!holds)
                throw new InvalidDataException($"The saved trainer is damaged: {what} is wrong.");
        }
    }
}
