namespace HPD.ML.DataSources;

/// <summary>Reads a CSV file from start to end, one record or one large piece at a time.</summary>
internal sealed class CsvReader : IDisposable
{
    private readonly CsvOptions _options;
    private readonly StreamReader _reader;
    private char[] _buffer = new char[1 << 14];
    private int _start; // what was read from the file and not given yet
    private int _end;
    private bool _isAll;

    /// <summary>Opens a file at its first row.</summary>
    public CsvReader(string path, CsvOptions options)
    {
        _options = options;
        _reader = new StreamReader(path, options.Encoding, detectEncodingFromByteOrderMarks: true, bufferSize: 1 << 16);
        try
        {
            Header = options.HasHeader ? ReadRecord() : null;
            for (int skipped = 0; skipped < options.SkipRows && ReadRow() is not null;)
                skipped++;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The first record of the file. Null if there is none, or it should not be a header.</summary>
    public string? Header { get; }

    /// <summary>True if all of the file was given.</summary>
    public bool Ended => _isAll && _start == _end;

    /// <summary>The next record that is not a comment, or null at the end.</summary>
    public string? ReadRow()
    {
        string? record;
        do
            record = ReadRecord();
        while (record is not null && CsvRecords.IsComment(record, _options));
        return record;
    }

    private string? ReadRecord()
    {
        while (true)
        {
            var rest = _buffer.AsSpan(_start, _end - _start);
            if (rest.Length > 0 && CsvRecords.TryFindEnd(rest, _options, _isAll, out int length, out int next))
            {
                _start += next;
                return rest[..length].ToString();
            }
            if (_isAll)
                return rest.IsEmpty ? null : throw CsvRecords.NeverClosed(rest, _options);

            // More of the file, in a larger buffer if this is only the start of a record.
            var buffer = rest.Length > _buffer.Length / 2 ? new char[Larger(_buffer.Length)] : _buffer;
            rest.CopyTo(buffer);
            (_buffer, _start, _end) = (buffer, 0, rest.Length);
            Fill(_buffer, ref _end);
        }
    }

    /// <summary>Puts whole records in a buffer, as many as fit, and at least one. Gives the number of characters.</summary>
    public int ReadPiece(ref char[] buffer, int pieceLength)
    {
        int length = _end - _start;
        if (buffer.Length < Math.Max(pieceLength, length + 1))
            buffer = new char[Math.Max(pieceLength, length + 1)];
        _buffer.AsSpan(_start, length).CopyTo(buffer);
        (_start, _end) = (0, 0);
        while (true)
        {
            Fill(buffer, ref length);
            if (_isAll)
                return length; // who reads the records finds a quote that is not closed

            int end = CsvRecords.EndOfLast(buffer.AsSpan(0, length), _options);
            if (end > 0)
            {
                _end = length - end;
                if (_buffer.Length < _end)
                    _buffer = new char[_end];
                buffer.AsSpan(end, _end).CopyTo(_buffer);
                return end;
            }
            Array.Resize(ref buffer, Larger(buffer.Length));
        }
    }

    private void Fill(char[] buffer, ref int length)
    {
        if (_isAll)
            return;
        length += _reader.ReadBlock(buffer, length, buffer.Length - length);
        _isAll = length < buffer.Length;
    }

    private static int Larger(int length)
        => length < Array.MaxLength ? (int)Math.Min(2L * length, Array.MaxLength)
            : throw new InvalidOperationException(
                "A row of the CSV file is longer than two billion characters. A quote is probably opened and never closed.");

    public void Dispose() => _reader.Dispose();
}
