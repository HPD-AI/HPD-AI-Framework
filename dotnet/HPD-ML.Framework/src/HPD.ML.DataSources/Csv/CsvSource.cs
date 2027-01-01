namespace HPD.ML.DataSources;

using System.Buffers;
using System.Text;
using System.Text.Unicode;
using HPD.ML.Abstractions;

/// <summary>
/// A CSV file as batches of typed columns. A field without text is missing; NaN is a number. Whole numbers with gaps
/// stay whole numbers.
/// </summary>
public sealed class CsvSource : TextFileSource
{
    private readonly CsvOptions _options;
    private DataSchema _schema = new();

    private CsvSource(string path, CsvOptions options) : base(path, options.Encoding, keep: false) => _options = options;

    public override DataSchema Schema => _schema;

    /// <summary>Opens a file and takes the columns' types from its rows (see <see cref="CsvOptions.InferenceScanRows"/>).</summary>
    public static CsvSource Open(string path, CsvOptions? options = null)
    {
        var source = new CsvSource(path, options ?? new());
        var names = source.Index();
        source._schema = source.Infer(names);
        return source;
    }

    /// <summary>Opens a file whose columns, in the order of its fields, are these.</summary>
    public static CsvSource Open(string path, DataSchema schema, CsvOptions? options = null)
    {
        foreach (var field in schema.Fields)
            if (!FieldColumn.Reads(field.Type))
                throw new NotSupportedException($"Column '{field.Name}' is {field.Type}, which a CSV file cannot hold.");
        var source = new CsvSource(path, options ?? new());
        source.Index();
        source._schema = schema;
        return source;
    }

    /// <summary>Finds the blocks and gives the columns' names.</summary>
    private string[] Index()
    {
        if (_options.Separator > 127 || _options.Quote > 127 || _options.CommentPrefix > 127)
            throw new NotSupportedException("The separator, quote and comment prefix of a CSV file must be ASCII characters.");
        byte quote = (byte)_options.Quote, separator = (byte)_options.Separator;

        using var stream = Open();
        var buffer = new byte[1 << 16];
        int start = 0, end = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        bool isAll = end < buffer.Length;
        long at = 0;                                    // where buffer[start] is in the file
        if (end >= 3 && buffer.AsSpan(0, 3).SequenceEqual(Encoding.UTF8.Preamble))
            (start, at) = (3, 3);

        var offsets = new List<long>();
        string[]? names = null;
        long records = 0, after = at;
        int skip = _options.SkipRows;
        long most = _options.MaxRows ?? long.MaxValue;
        while (records < most || names is null && _options.HasHeader)
        {
            var rest = buffer.AsSpan(start, end - start);
            bool comment = _options.CommentPrefix is { } prefix && !rest.IsEmpty && rest[0] == (byte)prefix;
            if (rest.IsEmpty || !CsvRecords.TryFindEnd(rest, quote, separator, (byte)'\r', (byte)'\n', comment, isAll, out int length, out int next))
            {
                if (isAll)
                {
                    if (!rest.IsEmpty)
                        throw CsvRecords.NeverClosed(Encoding.UTF8.GetString(rest), _options);
                    break;
                }
                var larger = rest.Length > buffer.Length / 2 ? new byte[checked(buffer.Length * 2)] : buffer;
                rest.CopyTo(larger);
                (buffer, start, end) = (larger, 0, rest.Length);
                end += stream.ReadAtLeast(buffer.AsSpan(end), buffer.Length - end, throwOnEndOfStream: false);
                isAll = end < buffer.Length;
                continue;
            }

            if (!comment)
            {
                if (names is null && _options.HasHeader)
                    names = Split(rest[..length]);
                else if (skip > 0)
                    skip--;
                else
                {
                    names ??= [.. Split(rest[..length]).Select((_, i) => $"Column{i}")];
                    if (records++ % BlockRows == 0)
                        offsets.Add(at);
                    after = at + next;
                }
            }
            start += next;
            at += next;
        }

        offsets.Add(after);
        Offsets = [.. offsets];
        Records = records;
        return names ?? throw new InvalidOperationException(
            _options.HasHeader ? $"CSV file is empty: '{Path}'." : $"The CSV file '{Path}' has no row to take its columns from.");
    }

    private string[] Split(ReadOnlySpan<byte> record)
        => ParseLine(Encoding.UTF8.GetString(record), _options.Separator, _options.Quote);

    /// <summary>Parses a single CSV record respecting quotes.</summary>
    internal static string[] ParseLine(string line, char separator, char quote)
    {
        var texts = new List<string>();
        var fields = new CsvFields(line, separator, quote);
        while (fields.MoveNext())
            texts.Add(fields.Current.ToString());
        return [.. texts];
    }

    private DataSchema Infer(string[] names)
    {
        var hints = Array.ConvertAll(names, name => _options.TypeHints?.GetValueOrDefault(name));
        long most = _options.InferenceScanRows > 0 ? _options.InferenceScanRows : long.MaxValue;
        var found = new Type?[BlockCount][];
        try
        {
            // All records are read even where the types are given, so that a field that is not text is found at once.
            Parallel.For(0, BlockCount, block =>
            {
                var types = found[block] = new Type?[names.Length];
                long left = most - BlockStart(block);
                ForEachRecord(block, (line, row) =>
                {
                    if (row >= left)
                        return;
                    var fields = new CsvFields(line, _options.Separator, _options.Quote);
                    for (int i = 0; i < names.Length && fields.MoveNext(); i++)
                        if (hints[i] is null && types[i] != typeof(string) && fields.Current.Trim() is { IsEmpty: false } field)
                            types[i] = WidenType(types[i], field);
                });
            });
        }
        catch (AggregateException errors)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(errors.InnerExceptions[0]);
        }

        return new(names.Select((name, i) => new DataField(name,
            TypeOf(name, hints[i] ?? found.Select(block => block[i]).Aggregate((Type?)null, WiderType)))));
    }

    /// <summary>The column type for a type hint or an inferred type; null, for a column without values, is text.</summary>
    internal static DataType TypeOf(string name, Type? type)
        => type is null || type == typeof(string) ? DataType.Text
        : type == typeof(bool) ? DataType.Bool
        : type == typeof(sbyte) ? DataType.Int8
        : type == typeof(short) ? DataType.Int16
        : type == typeof(int) ? DataType.Int32
        : type == typeof(long) ? DataType.Int64
        : type == typeof(byte) ? DataType.UInt8
        : type == typeof(ushort) ? DataType.UInt16
        : type == typeof(uint) ? DataType.UInt32
        : type == typeof(ulong) ? DataType.UInt64
        : type == typeof(Half) ? DataType.Float16
        : type == typeof(float) ? DataType.Float32
        : type == typeof(double) ? DataType.Float64
        : type == typeof(DateTime) ? DataType.Timestamp(TimeUnit.Microsecond)
        : type == typeof(DateOnly) ? DataType.Date
        : type == typeof(TimeOnly) ? DataType.Time(TimeUnit.Microsecond)
        : type == typeof(decimal) ? DataType.Decimal(38, 18)
        : type == typeof(Guid) ? DataType.Uuid
        : throw new NotSupportedException(
            $"Column '{name}' is given as {type.Name}, which no column holds. Open the file with a DataSchema that names its type.");

    /// <summary>
    /// The narrowest type that can read the text and everything read before it. Numbers widen from int to
    /// long to double; any other mix is text.
    /// </summary>
    internal static Type WidenType(Type? current, ReadOnlySpan<char> text)
    {
        if ((current is null || current == typeof(int)) && CsvValue.Numbers.TryParse(text, out int _))
            return typeof(int);
        if ((current is null || current == typeof(int) || current == typeof(long)) && CsvValue.Numbers.TryParse(text, out long _))
            return typeof(long);
        if (current != typeof(bool) && double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _))
            return typeof(double);
        if ((current is null || current == typeof(bool)) && bool.TryParse(text, out _))
            return typeof(bool);
        return typeof(string);
    }

    /// <summary>The type that can read what each of two types can, where null is what no field has decided yet.</summary>
    internal static Type? WiderType(Type? a, Type? b)
    {
        if (a is null || b is null || a == b)
            return a ?? b;
        int size = Math.Max(Size(a), Size(b));
        return Size(a) < 0 || Size(b) < 0 ? typeof(string) : size == 2 ? typeof(double) : typeof(long);

        static int Size(Type type) => type == typeof(int) ? 0 : type == typeof(long) ? 1 : type == typeof(double) ? 2 : -1;
    }

    private delegate void Record(ReadOnlySpan<char> line, int row);

    private void ForEachRecord(int block, Record work)
    {
        var (bytes, length) = ReadBytes(block);
        var chars = ArrayPool<char>.Shared.Rent(Encoding.UTF8.GetMaxCharCount(length));
        try
        {
            if (!_options.ReplaceInvalidText && !Utf8.IsValid(bytes.AsSpan(0, length)))
                throw new InvalidDataException(
                    $"'{Path}' has bytes that are not UTF-8 among rows {BlockStart(block)} to {BlockStart(block + 1) - 1}. " +
                    "Fix the file, give its Encoding, or set ReplaceInvalidText.");
            var records = new CsvRecords(chars.AsSpan(0, Encoding.UTF8.GetChars(bytes.AsSpan(0, length), chars)), _options);
            for (int row = 0; row < RowsOf(block) && records.MoveNext(); row++)
                work(records.Current, row);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
            ArrayPool<char>.Shared.Return(chars);
        }
    }

    private protected override void Decode(int block, IReadOnlyList<int> columns, FieldColumn[] builders)
    {
        // For every field up to the last one wanted, which of the columns asked for it is, or -1.
        var wanted = new int[columns.Count == 0 ? 0 : columns.Max() + 1];
        wanted.AsSpan().Fill(-1);
        for (int i = 0; i < columns.Count; i++)
            wanted[columns[i]] = i;

        ForEachRecord(block, (line, row) =>
        {
            var fields = new CsvFields(line, _options.Separator, _options.Quote);
            int at = 0;
            for (; at < wanted.Length && fields.MoveNext(); at++)
                if (wanted[at] >= 0)
                    Add(builders[wanted[at]], columns[wanted[at]], fields.Current, fields.IsQuoted, block, row);
            // The line is shorter than the header.
            for (; at < wanted.Length; at++)
                if (wanted[at] >= 0)
                    Add(builders[wanted[at]], columns[wanted[at]], default, false, block, row);
        });
    }

    private void Add(FieldColumn column, int at, ReadOnlySpan<char> text, bool isQuoted, int block, int row)
    {
        var field = Schema[at];
        bool isText = field.Type.Kind == DataKind.Text;
        if (!(isText && isQuoted))
            text = text.Trim();
        if (text.IsEmpty && !(isText && isQuoted))
        {
            if (_options.MissingValuePolicy == MissingValuePolicy.Error)
                throw new InvalidOperationException($"Missing value in column '{field.Name}' at row {BlockStart(block) + row} of '{Path}'.");
            column.Missing();
        }
        else if (!column.Add(text))
            throw new InvalidDataException(
                $"Row {BlockStart(block) + row} of '{Path}' holds '{text}' in column '{field.Name}', which is not {field.Type}. " +
                "Give the column another type, or fix the file.");
    }
}
