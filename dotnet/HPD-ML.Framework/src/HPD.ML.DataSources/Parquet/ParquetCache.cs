namespace HPD.ML.DataSources;

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Says what a handle's rows are made of, as text, from its plan: the source files, and the steps that can be looked
/// at. What cannot be looked at is named, and then the caller's key has to stand for it.
/// </summary>
internal sealed class Plan
{
    private readonly StringBuilder _text = new("hpd-cache 1\n");

    /// <summary>The first thing found that cannot be looked at, or null.</summary>
    public string? Opaque { get; private set; }

    public string Fingerprint(string? key)
    {
        if (key is not null)
            Line("key", key);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_text.ToString())));
    }

    // Every part says its length, so that no two lists of parts read alike.
    private void Line(params ReadOnlySpan<string> parts)
    {
        foreach (var part in parts)
            _text.Append(part.Length).Append(':').Append(part);
        _text.Append('\n');
    }

    private void Cannot(string what) => Opaque ??= what;

    private void Columns(DataSchema schema)
    {
        foreach (var field in schema.Fields.Where(f => !f.IsHidden))
            Line("column", field.Name, field.Type.ToString(),
                field.Type.Categories is { } map ? string.Concat(Enumerable.Range(0, map.Count).Select(i => $"{map[i].Length}:{map[i]}")) : "");
    }

    public void Add(IDataHandle data)
    {
        switch (data)
        {
            case CachedFile cached:
                Line("cache", cached.Fingerprint);
                break;
            case ParquetScan scan when scan.Version is { } version:
                Line("parquet", scan.Identity.ToString("x16"), version.ToString("x16"));
                Columns(scan.Schema);
                break;
            case TextFileSource text:
                Line("text", text.GetType().Name, text.Identity.ToString("x16"), text.Settings);
                Columns(text.Schema);
                break;
            case FilterNode filter:
                if (filter.Condition is { } condition)
                    Line("filter", Expression(condition, filter.Input.Schema));
                else
                {
                    Cannot("a filter by a delegate");
                    Line("filter by a delegate");
                }
                Add(filter.Input);
                break;
            case SelectNode select:
                Line(["select", .. select.From.Select((from, i) => $"{from} {select.Schema[i].Name}")]);
                Add(select.Input);
                break;
            case ComputeNode compute:
                if (compute.Expression is { } expression)
                    Line("compute", compute.Names.Single(), Expression(expression, compute.Input.Schema));
                else
                {
                    Cannot($"a step that computes {string.Join(", ", compute.Names.Select(n => $"'{n}'"))} by a delegate, as every transform's does");
                    Line(["computed by a delegate", .. compute.Names]);
                    Columns(compute.Schema);
                }
                Add(compute.Input);
                break;
            case ConcatNode concat:
                Line("concat", concat.Sources.Count.ToString(CultureInfo.InvariantCulture));
                foreach (var source in concat.Sources)
                    Add(source);
                break;
            case StatefulNode stateful:
                Cannot("a step that carries state from row to row");
                Line("stateful");
                Columns(stateful.Schema);
                Add(stateful.Source);
                break;
            case PlanNode { Input: { } input } step:
                Cannot("a delegate step");
                Line("delegate step");
                Columns(step.Schema);
                Add(input);
                break;
            default:
                Cannot(data switch
                {
                    Table or TableView or CachedTable => "data in memory",
                    ParquetScan => "Parquet sources that give no version",
                    _ => $"a source of the type {data.GetType().Name}"
                });
                Line("source", data.RowCount?.ToString(CultureInfo.InvariantCulture) ?? "");
                Columns(data.Schema);
                break;
        }
    }

    private string Expression(Expr expression, DataSchema schema)
    {
        var text = new StringBuilder();
        Write(expression);
        return text.ToString();

        void Write(Expr e)
        {
            text.Append(e.Op).Append('<').Append(e.Bind(schema)).Append(">(");
            if (e.Op == ExprOp.Column)
                Part(e.ColumnNames.Single());
            else if (e.Op == ExprOp.Literal)
            {
                if (Literal(e) is { } value)
                    Part(value);
                else
                    Cannot("an expression with a value of a type of your own");
            }
            foreach (var operand in e.Operands)
                Write(operand);
            text.Append(')');
        }

        void Part(string part) => text.Append(part.Length).Append(':').Append(part);
    }

    private static string? Literal(Expr e)
    {
        var invariant = CultureInfo.InvariantCulture;
        return e switch
        {
            Literal<bool> v => v.Value ? "true" : "false",
            Literal<sbyte> v => v.Value.ToString(invariant),
            Literal<short> v => v.Value.ToString(invariant),
            Literal<int> v => v.Value.ToString(invariant),
            Literal<long> v => v.Value.ToString(invariant),
            Literal<byte> v => v.Value.ToString(invariant),
            Literal<ushort> v => v.Value.ToString(invariant),
            Literal<uint> v => v.Value.ToString(invariant),
            Literal<ulong> v => v.Value.ToString(invariant),
            Literal<Half> v => BitConverter.HalfToUInt16Bits(v.Value).ToString(invariant),
            Literal<float> v => BitConverter.SingleToUInt32Bits(v.Value).ToString(invariant),
            Literal<double> v => BitConverter.DoubleToUInt64Bits(v.Value).ToString(invariant),
            Literal<decimal> v => v.Value.ToString(invariant),
            Literal<string> v => v.Value,
            Literal<byte[]> v => Convert.ToHexString(v.Value),
            Literal<DateTime> v => $"{v.Value.Ticks} {v.Value.Kind}",
            Literal<DateOnly> v => v.Value.DayNumber.ToString(invariant),
            Literal<TimeOnly> v => v.Value.Ticks.ToString(invariant),
            Literal<Guid> v => v.Value.ToString(),
            _ => null
        };
    }
}

/// <summary>
/// A cache file as data, with the schema of what was cached: its annotations, and its categorical columns, which the
/// file holds as text. Row groups are its blocks.
/// </summary>
internal sealed class CachedFile : ScanNode
{
    private readonly ParquetScan _file;
    private readonly DataSchema _schema;

    private CachedFile(ParquetScan file, DataSchema schema, string fingerprint)
        => (_file, _schema, Fingerprint) = (file, schema, fingerprint);

    /// <summary>What the file was made of.</summary>
    public string Fingerprint { get; }

    public static IDataHandle Open(IDataHandle data, string path, string? key, ParquetWriteOptions? options, CancellationToken ct)
    {
        var plan = new Plan();
        plan.Add(data);
        if (key is null && plan.Opaque is { } what)
            throw new InvalidOperationException(
                $"CacheTo cannot tell whether a cache of this data is still right, because it has {what}. Give a key that you " +
                "change whenever that changes, such as a hash of the saved model or a version of your code.");
        var fields = data.Schema.Fields.Where(f => !f.IsHidden).ToArray();
        ParquetWriter.Check(fields);
        foreach (var field in fields)
            if (field.Type.Kind != DataKind.Categorical && HoldsCategories(field.Type))
                throw new NotSupportedException(
                    $"Column '{field.Name}' holds categorical values within {field.Type}, which a cache would give back as text.");

        string fingerprint = plan.Fingerprint(key);
        if (!File.Exists(path) || Made(path) != fingerprint)
            ParquetWriter.Write(data, path, options, ct, new Dictionary<string, string> { [Note.CacheKey] = fingerprint });

        var file = (ParquetScan)ParquetDataHandle.Create([new FileRandomAccessSource(path)]);
        return new CachedFile(file, new DataSchema(fields) { Level = data.Schema.Level }, fingerprint);
    }

    private static bool HoldsCategories(DataType type)
        => type.Kind == DataKind.Categorical
        || type.Element is { } element && HoldsCategories(element)
        || type.Fields.Any(f => HoldsCategories(f.Type));

    /// <summary>What an existing cache says it was made of. A file that is not a cache is never written over.</summary>
    private static string Made(string path)
    {
        Exception? damage = null;
        try
        {
            if (ParquetScan.FooterValue(new FileRandomAccessSource(path), Note.CacheKey) is { } made)
                return made;
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException)
        {
            damage = error;
        }
        throw new IOException($"'{path}' is not a cache that CacheTo made, so it is not written over. Remove it, or name another file.", damage);
    }

    public override DataSchema Schema => _schema;
    public override int BlockCount => _file.BlockCount;
    public override long BlockStart(int block) => _file.BlockStart(block);
    public override ulong Identity => _file.Identity;
    public override ulong? Version => _file.Version;

    public override FilterUse Uses(Expr<bool> condition)
        => condition.ColumnNames.Any(name => _schema[name].Type.Kind == DataKind.Categorical) ? FilterUse.Ignored : _file.Uses(condition);

    public override async ValueTask<ColumnBatch> ReadBlockAsync(
        int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
    {
        using var read = await _file.ReadBlockAsync(block, columns, filters, pool, ct).ConfigureAwait(false);
        var data = new ColumnData[columns.Count];
        try
        {
            for (int i = 0; i < data.Length; i++)
            {
                var type = _schema[columns[i]].Type;
                data[i] = type.Kind == DataKind.Categorical ? Coded(read[i], type.Categories!, pool) : read[i].Retain();
            }
        }
        catch
        {
            foreach (var column in data)
                column?.Dispose();
            throw;
        }
        return new(new DataSchema(columns.Select(c => _schema[c])), data, read.Rows, read.Sequence, read.Sources);
    }

    private static ColumnData Coded(ColumnData values, CategoryMap categories, BatchPool pool)
    {
        var text = values.Text();
        using var codes = new ColumnWriter<int>(capacity: values.Length, pool: pool);
        // A dictionary's entries are looked up once; plain values, one by one.
        var entries = new Dictionary<int, int>();
        for (int row = 0; row < values.Length; row++)
        {
            if (!values.Validity[row])
            {
                codes.AppendMissing();
                continue;
            }
            int code;
            if (!text.IsDictionary)
                code = Code(text[row]);
            else if (!entries.TryGetValue(text.Codes[row], out code))
                entries[text.Codes[row]] = code = Code(text[row]);
            codes.Append(code);
        }
        return ColumnData.Categorical(codes.Finish(), categories);

        int Code(ReadOnlySpan<byte> value) => categories.TryGetCode(Encoding.UTF8.GetString(value), out int code) ? code
            : throw new InvalidDataException("The cache holds a value that is not among its column's categories.");
    }
}
