namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>Computes some rows ahead, all at once, and gives them one by one.</summary>
/// <param name="data">A handle for one pass over its rows in parts.</param>
/// <param name="names">The columns to give.</param>
internal sealed class AheadCursor(ColumnsDataHandle data, string[] names) : IRowCursor
{
    private const int FewestRows = 64;
    private const int MostNumbers = 1 << 21; // so that long lists do not fill the memory
    private static readonly int MostRows = 1024 * Math.Max(4, Environment.ProcessorCount);

    private readonly long _all = data.RowCount!.Value;
    private long _read;
    private IRowCursor? _part;
    private int _mostRows = MostRows;

    public IRow Current => _part?.Current ?? throw new InvalidOperationException("Call MoveNext first.");

    public bool MoveNext()
    {
        while (_part is null || !_part.MoveNext())
        {
            _part?.Dispose();
            _part = null;
            if (_read == _all)
                return false;
            _part = Next();
        }
        return true;
    }

    public void Dispose() => _part?.Dispose();

    private IRowCursor Next()
    {
        // At most a quarter more than were asked for, because some only want a few.
        int count = (int)Math.Min(_all - _read, Math.Clamp(_read / 4, Math.Min(FewestRows, _mostRows), _mostRows));
        var part = data.Part(names, _read, count);
        _read += count;
        InMemoryDataHandle rows;
        try
        {
            rows = part.Read(names, null);
        }
        catch (Exception)
        {
            // The rows before the one that fails come out first, and then its error.
            return part.OneByOne(names);
        }

        long numbers = names.Sum(name => (rows.Column(name).GetValue(0) as Array)?.LongLength ?? 0);
        _mostRows = (int)Math.Clamp(MostNumbers / Math.Max(numbers, 1), 1, MostRows);
        return rows.GetCursor(names);
    }
}
