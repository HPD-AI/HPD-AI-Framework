namespace HPD.ML.DataSources;

using System.Runtime.ExceptionServices;

/// <summary>Reads the rows of a file in large pieces, which several cores work on at once.</summary>
internal static class CsvText
{
    /// <summary>How many characters a core takes at a time, or more if a row is longer. Tests make it smaller.</summary>
    internal static int PieceLength { get; set; } = 1 << 20;

    /// <summary>What a core does with a piece: it takes at most so many rows, and says how many it took.</summary>
    public delegate (T Result, long Rows) Work<T>(CsvRecords records, long mostRows);

    /// <summary>
    /// Does some work for every piece after the header, and gives the results in the order of the file. If some fail,
    /// the error is the first one in the file.
    /// </summary>
    /// <param name="mostRows">If not null, only so many rows are read, and by one core, which knows how many came before.</param>
    public static List<T> ReadPieces<T>(string path, CsvOptions options, long? mostRows, Work<T> work)
    {
        using var reader = new CsvReader(path, options);
        var results = new List<T?>();
        var gate = new Lock();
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
                    length = reader.ReadPiece(ref buffer, PieceLength);
                    ended |= reader.Ended;
                }
                catch (Exception error)
                {
                    Fail(piece, error);
                    return false;
                }
            }

            try
            {
                var (result, taken) = work(new(buffer.AsSpan(0, length), options), mostRows - rows ?? long.MaxValue);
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
}
