namespace HPD.ML.DataSources;

using System.Runtime.ExceptionServices;

/// <summary>Reads the rows of a file in large pieces, which several cores work on at once.</summary>
internal static class CsvText
{
    /// <summary>How many characters a core takes at a time, or more if a line is longer. Tests make it smaller.</summary>
    internal static int PieceLength { get; set; } = 1 << 20;

    /// <summary>What a core does with a piece: it takes the lines of at most so many rows, and says how many it took.</summary>
    public delegate (T Result, long Rows) Work<T>(CsvLines lines, long mostRows);

    /// <summary>
    /// Does some work for every piece after the header, and gives the results in the order of the file. If some fail,
    /// the error is the first one in the file.
    /// </summary>
    /// <param name="mostRows">If not null, only so many rows are read, and by one core, which knows how many came before.</param>
    public static List<T> ReadPieces<T>(string path, CsvOptions options, long? mostRows, Work<T> work)
    {
        using var reader = Open(path, options, out _);
        var results = new List<T?>();
        var gate = new Lock();
        char[] rest = []; // the start of a line whose end is in the next piece
        long rows = 0;
        bool ended = mostRows <= 0;
        (int Piece, Exception Error)? first = null;

        // True if there was a piece. The buffer belongs to one core.
        bool TakePiece(ref char[] buffer)
        {
            int length, piece;
            lock (gate)
            {
                if (ended)
                    return false;
                piece = results.Count;
                results.Add(default);
                try
                {
                    length = Read(ref buffer);
                }
                catch (Exception error)
                {
                    Fail(piece, error);
                    return false;
                }
            }

            try
            {
                var (result, taken) = work(new(buffer.AsSpan(0, length), options.CommentPrefix), mostRows - rows ?? long.MaxValue);
                lock (gate)
                {
                    results[piece] = result;
                    rows += taken;
                    ended |= rows >= mostRows;
                }
            }
            catch (Exception error)
            {
                lock (gate)
                    Fail(piece, error);
            }
            return true;
        }

        void Fail(int piece, Exception error)
        {
            if (first is null || piece < first.Value.Piece)
                first = (piece, error);
            ended = true; // Those that were taken before are still finished.
        }

        // Whole lines, as many as fit in a piece.
        int Read(ref char[] buffer)
        {
            if (buffer.Length < Math.Max(PieceLength, rest.Length + 1))
                buffer = new char[Math.Max(PieceLength, rest.Length + 1)];
            rest.CopyTo(buffer, 0);
            int length = rest.Length;
            while (true)
            {
                int searched = length;
                length += reader.ReadBlock(buffer, length, buffer.Length - length);
                if (length < buffer.Length)
                {
                    ended = true;
                    rest = [];
                    return length;
                }

                // A \r at the very end may be half of a \r\n.
                int end = buffer.AsSpan(searched, length - searched - 1).LastIndexOfAny('\r', '\n') + searched;
                if (buffer[length - 1] == '\n')
                    end = length - 1;
                else if (end >= searched && buffer[end] == '\r' && buffer[end + 1] == '\n')
                    end++;
                if (end >= searched)
                {
                    rest = buffer.AsSpan(end + 1, length - end - 1).ToArray();
                    return end + 1;
                }
                // The last character is looked at again, because it may be a \r.
                Array.Resize(ref buffer, checked(buffer.Length * 2));
                if (buffer[length - 1] == '\r')
                {
                    int next = reader.Peek();
                    if (next == '\n')
                        buffer[length++] = (char)reader.Read();
                    rest = [];
                    return length;
                }
            }
        }

        void TakeAll()
        {
            char[] buffer = [];
            while (TakePiece(ref buffer)) { }
        }

        if (mostRows is not null)
            TakeAll();
        else
        {
            char[] buffer = [];
            // Most files are one piece, which needs no other core.
            if (TakePiece(ref buffer) && !ended)
                Parallel.For(0, Environment.ProcessorCount, core =>
                {
                    var own = core == 0 ? buffer : [];
                    while (TakePiece(ref own)) { }
                });
        }

        if (first is { } failed)
            ExceptionDispatchInfo.Throw(failed.Error);
        return results!;
    }

    /// <summary>A reader that is at the first row.</summary>
    public static StreamReader Open(string path, CsvOptions options, out string? header)
    {
        var reader = new StreamReader(path, options.Encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
        try
        {
            header = options.HasHeader ? reader.ReadLine() : null;
            for (int skipped = 0; skipped < options.SkipRows && reader.ReadLine() is { } line;)
                if (!IsComment(line, options.CommentPrefix))
                    skipped++;
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    public static bool IsComment(ReadOnlySpan<char> line, char? prefix) => prefix is { } start && line.Length > 0 && line[0] == start;
}

/// <summary>The lines of a text that are not comments, as <see cref="TextReader.ReadLine"/> would give them.</summary>
internal ref struct CsvLines(ReadOnlySpan<char> text, char? comment)
{
    private ReadOnlySpan<char> _rest = text;

    public ReadOnlySpan<char> Current { get; private set; }

    public bool MoveNext()
    {
        while (_rest.Length > 0)
        {
            int end = _rest.IndexOfAny('\r', '\n');
            if (end < 0)
            {
                Current = _rest;
                _rest = default;
            }
            else
            {
                Current = _rest[..end];
                _rest = _rest[(end + (_rest[end] == '\r' && end + 1 < _rest.Length && _rest[end + 1] == '\n' ? 2 : 1))..];
            }
            if (!CsvText.IsComment(Current, comment))
                return true;
        }
        return false;
    }
}
